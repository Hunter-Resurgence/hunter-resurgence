//! The game's memory from inside its own process, while the game's main thread waits in `init`.

use crate::game::Game;
use core::ffi::c_void;
use windows_sys::Win32::System::Diagnostics::Debug::FlushInstructionCache;
use windows_sys::Win32::System::LibraryLoader::GetModuleHandleW;
use windows_sys::Win32::System::Memory::{
    MEM_COMMIT, MEM_RESERVE, MEMORY_BASIC_INFORMATION, PAGE_EXECUTE_READ, PAGE_EXECUTE_READWRITE,
    PAGE_EXECUTE_WRITECOPY, PAGE_GUARD, PAGE_NOACCESS, PAGE_READONLY, PAGE_READWRITE,
    PAGE_WRITECOPY, VirtualAlloc, VirtualProtect, VirtualQuery,
};
use windows_sys::Win32::System::Threading::GetCurrentProcess;

/// Bytes the process holds differently than the suspended game did, kept as the suspended game held them.
struct Original {
    at: u32,
    bytes: Vec<u8>,
}

pub struct InProcGame {
    image: u32,
    originals: Vec<Original>,
}

impl InProcGame {
    /// `entry`, `entry_bytes`: the exe's entry point and its bytes before the launcher wrote its jump there.
    ///
    /// The fixes' checks were written against the suspended game, before the loader filled the exe's import slots: some compare a slot with the place of
    /// its import's name. So every slot of an import with a name table reads as that table's value, and the entry reads as it was before the jump. A write
    /// to them changes what they read, as it did in the suspended game.
    pub fn new(entry: u32, entry_bytes: &[u8]) -> Self {
        // SAFETY: a null name asks for the exe, which stays loaded.
        let image = unsafe { GetModuleHandleW(core::ptr::null()) } as u32;
        let mut originals = imports(image);
        originals.push(Original {
            at: entry,
            bytes: entry_bytes.to_vec(),
        });
        InProcGame { image, originals }
    }
}

impl Game for InProcGame {
    fn image(&self) -> u32 {
        self.image
    }

    fn read(&mut self, address: u32, count: usize) -> Option<Vec<u8>> {
        let mut bytes = raw(address, count)?;
        for o in &self.originals {
            if let Some((here, there, n)) = overlap(address, count, o.at, o.bytes.len()) {
                bytes[here..here + n].copy_from_slice(&o.bytes[there..there + n]);
            }
        }
        Some(bytes)
    }

    fn write(&mut self, address: u32, bytes: &[u8]) -> bool {
        let at = address as usize as *mut c_void;
        let mut old = 0;
        // SAFETY: `VirtualProtect` succeeds only when every page of the range is committed; the game's own code does not run meanwhile.
        unsafe {
            if VirtualProtect(at, bytes.len(), PAGE_EXECUTE_READWRITE, &mut old) == 0 {
                return false;
            }
            core::ptr::copy_nonoverlapping(bytes.as_ptr(), at.cast::<u8>(), bytes.len());
            VirtualProtect(at, bytes.len(), old, &mut old);
            FlushInstructionCache(GetCurrentProcess(), at, bytes.len());
        }
        for o in &mut self.originals {
            if let Some((here, there, n)) = overlap(o.at, o.bytes.len(), address, bytes.len()) {
                o.bytes[here..here + n].copy_from_slice(&bytes[there..there + n]);
            }
        }
        true
    }

    fn allocate(&mut self, size: usize, writable: bool) -> u32 {
        let protect = if writable {
            PAGE_EXECUTE_READWRITE
        } else {
            PAGE_EXECUTE_READ
        };
        // SAFETY: a new allocation; it touches no existing memory.
        unsafe { VirtualAlloc(core::ptr::null(), size, MEM_COMMIT | MEM_RESERVE, protect) as u32 }
    }
}

/// Where `[a, a + a_len)` and `[b, b + b_len)` meet: the offset into the first, the offset into the second and the length; `None` when they do not.
fn overlap(a: u32, a_len: usize, b: u32, b_len: usize) -> Option<(usize, usize, usize)> {
    let (a, b) = (u64::from(a), u64::from(b));
    let start = a.max(b);
    let end = (a + a_len as u64).min(b + b_len as u64);
    (start < end).then(|| {
        (
            (start - a) as usize,
            (start - b) as usize,
            (end - start) as usize,
        )
    })
}

const READABLE: u32 = PAGE_READONLY
    | PAGE_READWRITE
    | PAGE_WRITECOPY
    | PAGE_EXECUTE_READ
    | PAGE_EXECUTE_READWRITE
    | PAGE_EXECUTE_WRITECOPY;

/// The process's bytes, or `None` unless every page of the range is committed and readable.
fn raw(address: u32, count: usize) -> Option<Vec<u8>> {
    if count == 0 {
        return Some(Vec::new());
    }
    let start = address as usize;
    let end = start.checked_add(count)?;
    let mut at = start;
    while at < end {
        // SAFETY: `VirtualQuery` only describes the address space.
        let mut info: MEMORY_BASIC_INFORMATION = unsafe { core::mem::zeroed() };
        if unsafe {
            VirtualQuery(
                at as *const c_void,
                &mut info,
                size_of::<MEMORY_BASIC_INFORMATION>(),
            )
        } == 0
        {
            return None;
        }
        if info.State != MEM_COMMIT
            || info.Protect & (PAGE_GUARD | PAGE_NOACCESS) != 0
            || info.Protect & READABLE == 0
        {
            return None;
        }
        match (info.BaseAddress as usize).checked_add(info.RegionSize) {
            Some(next) => at = next,
            None => break,
        }
    }
    let mut bytes = vec![0u8; count];
    // SAFETY: every page of the range is committed and readable.
    unsafe { core::ptr::copy_nonoverlapping(start as *const u8, bytes.as_mut_ptr(), count) };
    Some(bytes)
}

fn u32_at(address: u32) -> Option<u32> {
    raw(address, 4).map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
}

/// The import slots of the exe at `image` with the values of their name tables.
fn imports(image: u32) -> Vec<Original> {
    let mut found = Vec::new();
    let Some(pe) = u32_at(image.wrapping_add(0x3C)).map(|at| image.wrapping_add(at)) else {
        return found;
    };
    let optional = pe.wrapping_add(24);
    // a 32-bit exe ("PE\0\0", PE32) with an import directory (the second data directory)
    if u32_at(pe) != Some(0x4550)
        || raw(optional, 2).as_deref() != Some(&[0x0B, 0x01][..])
        || u32_at(optional.wrapping_add(92)).is_none_or(|n| n < 2)
    {
        return found;
    }
    let Some(directory) = u32_at(optional.wrapping_add(104)).filter(|rva| *rva != 0) else {
        return found;
    };
    let mut descriptor = image.wrapping_add(directory);
    while let Some(d) = raw(descriptor, 20) {
        let field = |at: usize| u32::from_le_bytes([d[at], d[at + 1], d[at + 2], d[at + 3]]);
        let (names, slots) = (field(0), field(16));
        if d.iter().all(|b| *b == 0) {
            break;
        }
        if names != 0 && slots != 0 {
            let mut bytes = Vec::new();
            let mut at = image.wrapping_add(names);
            while let Some(value) = u32_at(at).filter(|v| *v != 0) {
                bytes.extend(value.to_le_bytes());
                at = at.wrapping_add(4);
            }
            found.push(Original {
                at: image.wrapping_add(slots),
                bytes,
            });
        }
        descriptor = descriptor.wrapping_add(20);
    }
    found
}
