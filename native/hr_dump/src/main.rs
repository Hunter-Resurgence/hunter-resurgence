//! Writes the dump of a game whose window does not respond (the launcher's hang record, docs/launcher.md#the-hang-record): `hr_dump <pid> <file>`,
//! and prints the milliseconds the write took (the game's threads are stopped for part of that time), then, on a line of its own, what the
//! game itself noted about a file read that Windows refused, when its stacks hold that (`refused`).
//! The file is not Windows' dump: it is built anew from it (`rebuild`), with only what a stack trace needs, so that nothing else can come along.
//! 32-bit only, like the game: a dump a 64-bit process writes of it holds the stacks of the layer that runs it, not the game's own.

/// Building the file from Windows' dump: pure bytes, so every rule is tested on a made-up dump.
#[cfg(all(windows, target_arch = "x86"))]
mod clean {
    const THREADS: u32 = 3;
    const MODULES: u32 = 4;
    const MEMORY: u32 = 5;
    const SYSTEM: u32 = 7;
    /// The parts of the 32-bit `CONTEXT` a stack trace reads: the flags, the segment registers, and ebp, eip, cs, eflags, esp, ss. The debug,
    /// floating-point, vector and general registers hold whatever the thread worked on.
    const KEPT: [(usize, usize); 3] = [(0, 4), (140, 156), (180, 204)];
    const CONTEXT: usize = 716;
    const EBP: usize = 180;

    fn u32_at(d: &[u8], at: usize) -> Option<u32> {
        Some(u32::from_le_bytes(d.get(at..at + 4)?.try_into().ok()?))
    }

    fn part(d: &[u8], at: usize, size: usize) -> Option<&[u8]> {
        d.get(at..at.checked_add(size)?)
    }

    /// A word that reads as text is dropped even when a call ends before it: four printable ASCII bytes, or two UTF-16 code units that are both
    /// printable Latin, Greek or Cyrillic. A real return address caught by this is a small loss for the trace.
    /// Text can still stay only as a word that equals the address after a call and is not caught here: two UTF-16 units of which at least one is outside those scripts (printable ASCII counts as Latin), or bytes of UTF-8, or of UTF-16 at an odd address, that are not all four printable ASCII.
    fn reads_as_text(word: u32) -> bool {
        let plain = |u: u32| matches!(u, 0x20..=0x7e | 0xa0..=0x24f | 0x370..=0x52f);
        word.to_le_bytes().iter().all(|b| matches!(b, 0x20..=0x7e))
            || plain(word & 0xffff) && plain(word >> 16)
    }

    /// The call instruction that ends where `before` ends, if one does.
    #[derive(Debug, PartialEq, Eq)]
    pub enum Call {
        /// `call rel32`, with where it goes: this many bytes from the return address.
        Relative(i32),
        /// `call r/m32`.
        Indirect,
    }

    /// `before` is the seven bytes in front of a would-be return address.
    pub fn call_before(before: &[u8; 7]) -> Option<Call> {
        if before[2] == 0xe8 {
            let rel = before[3..].try_into().expect("four bytes");
            return Some(Call::Relative(i32::from_le_bytes(rel)));
        }
        // FF /2: the length follows from the ModRM byte and, with one, the SIB byte
        (2..=7)
            .any(|len| {
                let code = &before[7 - len..];
                let (mode, rm) = (code[1] >> 6, code[1] & 7);
                let sib = mode != 3 && rm == 4;
                let displacement = match mode {
                    1 => 1,
                    2 => 4,
                    0 if rm == 5 || sib && len > 2 && code[2] & 7 == 5 => 4,
                    _ => 0,
                };
                code[0] == 0xff
                    && (code[1] >> 3) & 7 == 2
                    && len == 2 + usize::from(sib) + displacement
            })
            .then_some(Call::Indirect)
    }

    /// The new dump: the system, the modules (names without folders), the threads with the registers of `KEPT`, and their stacks, in which every
    /// word is zero that `is_return` does not take for a return address or that reads as text. `None`: not a dump this reads.
    pub fn rebuild(raw: &[u8], is_return: &mut dyn FnMut(u32) -> bool) -> Option<Vec<u8>> {
        if raw.get(..4)? != b"MDMP" {
            return None;
        }
        let (streams, directory) = (u32_at(raw, 8)? as usize, u32_at(raw, 12)? as usize);
        let stream = |kind: u32| -> Option<(usize, usize)> {
            (0..streams)
                .map(|i| directory + i * 12)
                .find(|&entry| u32_at(raw, entry) == Some(kind))
                .and_then(|entry| {
                    Some((
                        u32_at(raw, entry + 8)? as usize,
                        u32_at(raw, entry + 4)? as usize,
                    ))
                })
        };
        // the entries of a list stream: a count, then entries of `size` bytes each (the list may be padded after the count)
        let list = |kind: u32, size: usize| -> Option<Vec<&[u8]>> {
            let (at, bytes) = stream(kind)?;
            let count = u32_at(raw, at)? as usize;
            let first = at + bytes.checked_sub(count.checked_mul(size)?)?;
            (0..count)
                .map(|n| part(raw, first + n * size, size))
                .collect()
        };
        let modules = list(MODULES, 108)?;
        let threads = list(THREADS, 48)?;
        // the registers are read as the game's: x86 (processor architecture 0)
        let (system_at, _) = stream(SYSTEM)?;
        if part(raw, system_at, 2)? != [0, 0] {
            return None;
        }

        // header and directory, filled in at the end
        let mut out = vec![0u8; 32 + 4 * 12];
        fn put(out: &mut Vec<u8>, bytes: &[u8]) -> u32 {
            let at = out.len() as u32;
            out.extend_from_slice(bytes);
            out.resize(out.len().next_multiple_of(4), 0);
            at
        }
        fn set(out: &mut [u8], at: usize, value: u32) {
            out[at..at + 4].copy_from_slice(&value.to_le_bytes());
        }

        // the system without the service pack's text
        let mut system = part(raw, system_at, 56)?.to_vec();
        let empty = put(&mut out, &[0; 6]);
        set(&mut system, 24, empty);
        let system_at = put(&mut out, &system);

        let mut entries = (modules.len() as u32).to_le_bytes().to_vec();
        // the file names are kept on purpose: they show which overlay or graphics driver is inside the game
        for module in modules {
            let mut entry = [0u8; 108];
            entry[..76].copy_from_slice(&module[..76]);
            let name = u32_at(module, 20)? as usize;
            let wide = part(raw, name + 4, u32_at(raw, name)? as usize)?;
            let from = wide
                .as_chunks::<2>()
                .0
                .iter()
                .rposition(|c| c == b"\\\0" || c == b"/\0")
                .map_or(0, |i| 2 * i + 2);
            let mut string = ((wide.len() - from) as u32).to_le_bytes().to_vec();
            string.extend_from_slice(&wide[from..]);
            string.extend_from_slice(&[0, 0]);
            set(&mut entry, 20, put(&mut out, &string));
            // the record a debugger finds the symbols by: its id, and the PDB's name without a folder
            let record = part(
                raw,
                u32_at(module, 80)? as usize,
                u32_at(module, 76)? as usize,
            )?;
            if record.len() > 24 && record.starts_with(b"RSDS") {
                let path = record[24..].split(|&b| b == 0).next().unwrap_or_default();
                let file = path
                    .rsplit(|&b| b == b'\\' || b == b'/')
                    .next()
                    .unwrap_or_default();
                let mut kept = record[..24].to_vec();
                kept.extend_from_slice(file);
                kept.push(0);
                set(&mut entry, 76, kept.len() as u32);
                set(&mut entry, 80, put(&mut out, &kept));
            } else {
                set(&mut entry, 76, 0);
                set(&mut entry, 80, 0);
            }
            entries.extend_from_slice(&entry);
        }
        let modules_at = (put(&mut out, &entries), entries.len());

        let mut entries = (threads.len() as u32).to_le_bytes().to_vec();
        let mut stacks = Vec::new();
        for thread in threads {
            let mut entry = [0u8; 48];
            entry[..32].copy_from_slice(&thread[..32]);
            let start = u64::from_le_bytes(thread[24..32].try_into().ok()?);
            // the stack's addresses, for the frame pointer
            let bounds = start..start + u64::from(u32_at(thread, 32)?);
            let (size, at) = (u32_at(thread, 32)? as usize, u32_at(thread, 36)? as usize);
            // place 0: Windows lists the stack without bytes (seen for a suspended thread)
            if at != 0 && size != 0 {
                let stack = part(raw, at, size)?;
                let mut kept = vec![0u8; size];
                // by the address in the process: only whole words
                let skew = (start.wrapping_neg() % 4) as usize;
                for offset in (skew..size.saturating_sub(3)).step_by(4) {
                    let word = u32_at(stack, offset)?;
                    if !reads_as_text(word) && is_return(word) {
                        kept[offset..offset + 4].copy_from_slice(&word.to_le_bytes());
                    }
                }
                let kept_at = put(&mut out, &kept);
                set(&mut entry, 32, size as u32);
                set(&mut entry, 36, kept_at);
                stacks.extend_from_slice(&entry[24..40]);
            }
            let (size, at) = (u32_at(thread, 40)? as usize, u32_at(thread, 44)? as usize);
            // a thread without its registers (it was leaving) is listed with none; the others stay
            let context =
                part(raw, at, size.min(CONTEXT)).filter(|c| c.len() >= KEPT[KEPT.len() - 1].1);
            if let Some(context) = context {
                let mut kept = [0u8; CONTEXT];
                for (from, to) in KEPT {
                    kept[from..to].copy_from_slice(&context[from..to]);
                }
                // optimized code uses ebp like any register: only an address in the thread's stack is a frame pointer
                if !bounds.contains(&u64::from(u32_at(&kept, EBP)?)) {
                    set(&mut kept, EBP, 0);
                }
                // no extended state follows
                let flags = u32_at(&kept, 0)? & !0x40;
                set(&mut kept, 0, flags);
                set(&mut entry, 40, CONTEXT as u32);
                set(&mut entry, 44, put(&mut out, &kept));
            }
            entries.extend_from_slice(&entry);
        }
        let threads_at = (put(&mut out, &entries), entries.len());
        let mut memory = ((stacks.len() / 16) as u32).to_le_bytes().to_vec();
        memory.extend_from_slice(&stacks);
        let memory_at = (put(&mut out, &memory), memory.len());

        // signature, version; checksum 0; the time and the flags of the original
        out[..8].copy_from_slice(&raw[..8]);
        set(&mut out, 8, 4);
        set(&mut out, 12, 32);
        out[20..32].copy_from_slice(part(raw, 20, 12)?);
        for (i, (kind, (at, size))) in [
            (SYSTEM, (system_at, system.len())),
            (MODULES, modules_at),
            (THREADS, threads_at),
            (MEMORY, memory_at),
        ]
        .into_iter()
        .enumerate()
        {
            set(&mut out, 32 + i * 12, kind);
            set(&mut out, 32 + i * 12 + 4, size as u32);
            set(&mut out, 32 + i * 12 + 8, at);
        }
        Some(out)
    }
}

/// The game freezes when Windows refuses one of its file reads (#2616). Its own sentence about the refusal is then still on the waiting thread's
/// stack, where `clean` drops it like every text. It is read from Windows' dump and built anew from its numbers and the file's name without folders,
/// so nothing else of the stack can come along.
#[cfg(all(windows, target_arch = "x86"))]
mod refused {
    /// The longest sentence the game has room for.
    const LONGEST: usize = 512;

    /// The sentence about a read that was refused at once, else the one about a read that failed later (it names no file).
    pub fn read(raw: &[u8]) -> Option<String> {
        sentence(raw, b"ReadFileEx Failed: Error=", at_once)
            .or_else(|| sentence(raw, b"AsyncFile Read Failed: Error Code=", later))
    }

    /// The first text after `start` that `parse` knows whole.
    fn sentence(raw: &[u8], start: &[u8], parse: fn(&str) -> Option<String>) -> Option<String> {
        raw.windows(start.len())
            .enumerate()
            .filter(|(_, w)| *w == start)
            .find_map(|(at, _)| {
                let rest = &raw[at + start.len()..];
                let end = rest.iter().take(LONGEST).position(|&b| b == 0)?;
                // the folders may be in any code page
                parse(&String::from_utf8_lossy(&rest[..end]))
            })
    }

    /// `0x57 (87)`: the same number twice.
    fn error(text: &str) -> Option<u32> {
        let (hex, decimal) = text.strip_prefix("0x")?.split_once(" (")?;
        let code = u32::from_str_radix(hex, 16).ok()?;
        (decimal.parse() == Ok(code as i32)).then_some(code)
    }

    fn at_once(text: &str) -> Option<String> {
        let (code, rest) = text.split_once("), File=")?;
        let (path, rest) = rest.rsplit_once(", Offset=")?;
        let (offset, size) = rest.split_once(", Size=")?;
        let code = error(code)?;
        let (offset, size) = (offset.parse::<u32>().ok()?, size.parse::<u32>().ok()?);
        let name: String = path
            .rsplit(['/', '\\'])
            .next()?
            .chars()
            .map(|c| match c {
                ' '..='~' => c,
                _ => '?',
            })
            .collect();
        Some(format!(
            "ReadFileEx Failed: Error=0x{code:X} ({code}), File={name}, Offset={offset}, Size={size}"
        ))
    }

    fn later(text: &str) -> Option<String> {
        let (code, handle) = text.split_once("). File=")?;
        let code = error(code)?;
        matches!(handle, "Valid Handle" | "Invalid Handle").then(|| {
            format!("AsyncFile Read Failed: Error Code=0x{code:X} ({code}). File={handle}")
        })
    }
}

/// Windows' dump of the process, and what of it is code.
#[cfg(all(windows, target_arch = "x86"))]
mod dump {
    use super::clean::{self, Call};
    use std::ffi::c_void;
    use std::io;
    use std::path::Path;
    use std::ptr::null;
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, S_FALSE, S_OK};
    use windows_sys::Win32::System::Diagnostics::Debug::{
        IoFinishCallback, IoStartCallback, IoWriteAllCallback, MINIDUMP_CALLBACK_INFORMATION,
        MINIDUMP_CALLBACK_INPUT, MINIDUMP_CALLBACK_OUTPUT, MINIDUMP_TYPE,
        MiniDumpFilterModulePaths, MiniDumpNormal, MiniDumpWriteDump, ReadProcessMemory,
    };
    use windows_sys::Win32::System::Memory::{
        MEM_IMAGE, MEMORY_BASIC_INFORMATION, PAGE_EXECUTE, PAGE_EXECUTE_READ,
        PAGE_EXECUTE_READWRITE, PAGE_EXECUTE_WRITECOPY, VirtualQueryEx,
    };
    use windows_sys::Win32::System::Threading::{
        OpenProcess, PROCESS_QUERY_INFORMATION, PROCESS_VM_READ,
    };

    /// What Windows is asked for: stacks and modules, no heap.
    pub const FLAGS: MINIDUMP_TYPE = MiniDumpNormal | MiniDumpFilterModulePaths;

    /// The dump's output callback: `into` is the `Vec<u8>` the pieces go to.
    unsafe extern "system" fn into_memory(
        into: *mut c_void,
        input: *const MINIDUMP_CALLBACK_INPUT,
        output: *mut MINIDUMP_CALLBACK_OUTPUT,
    ) -> i32 {
        // SAFETY: Windows passes valid structures (packed, hence the unaligned reads), and `into` is the vector `raw` gave; `Io` is what an
        // IoWriteAll call holds.
        unsafe {
            let kind = (&raw const (*input).CallbackType).read_unaligned() as i32;
            if kind == IoStartCallback {
                // S_FALSE: the output comes here instead of going to a file
                (&raw mut (*output).Anonymous.Status).write_unaligned(S_FALSE);
            } else if kind == IoWriteAllCallback {
                let io = (&raw const (*input).Anonymous.Io).read_unaligned();
                let (at, len) = (io.Offset as usize, io.BufferBytes as usize);
                let raw = &mut *into.cast::<Vec<u8>>();
                if raw.len() < at + len {
                    raw.resize(at + len, 0);
                }
                std::ptr::copy_nonoverlapping(io.Buffer.cast::<u8>(), raw[at..].as_mut_ptr(), len);
                (&raw mut (*output).Anonymous.Status).write_unaligned(S_OK);
            } else if kind == IoFinishCallback {
                (&raw mut (*output).Anonymous.Status).write_unaligned(S_OK);
            }
        }
        // every other question keeps Windows' own answer
        1
    }

    /// A process opened for the dump and for reading its code.
    pub struct Target {
        handle: HANDLE,
        pid: u32,
    }

    impl Drop for Target {
        fn drop(&mut self) {
            // SAFETY: the handle `open` got.
            unsafe { CloseHandle(self.handle) };
        }
    }

    impl Target {
        pub fn open(pid: u32) -> io::Result<Self> {
            // SAFETY: no preconditions.
            let handle =
                unsafe { OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, 0, pid) };
            if handle.is_null() {
                return Err(io::Error::last_os_error());
            }
            Ok(Self { handle, pid })
        }

        /// Windows' own dump, which holds the stacks as they are: handed over piece by piece into memory, so it is never in a file.
        pub fn raw(&self, flags: MINIDUMP_TYPE) -> io::Result<Vec<u8>> {
            let mut raw = Vec::new();
            let callback = MINIDUMP_CALLBACK_INFORMATION {
                CallbackRoutine: Some(into_memory),
                CallbackParam: (&raw mut raw).cast(),
            };
            // SAFETY: the process handle is open, the callback gets the vector above, which outlives the call, and no file is needed.
            let ok = unsafe {
                MiniDumpWriteDump(
                    self.handle,
                    self.pid,
                    std::ptr::null_mut(),
                    flags,
                    null(),
                    null(),
                    &callback,
                )
            };
            if ok == 0 {
                return Err(io::Error::last_os_error());
            }
            Ok(raw)
        }

        /// Whether `address` lies in executable code of a loaded file.
        fn is_code(&self, address: u32) -> bool {
            // SAFETY: the structure is plain data, and the call writes at most its size.
            let mut info: MEMORY_BASIC_INFORMATION = unsafe { std::mem::zeroed() };
            let got = unsafe {
                VirtualQueryEx(
                    self.handle,
                    address as usize as *const _,
                    &mut info,
                    size_of::<MEMORY_BASIC_INFORMATION>(),
                )
            };
            got != 0
                && info.Type == MEM_IMAGE
                && info.Protect
                    & (PAGE_EXECUTE
                        | PAGE_EXECUTE_READ
                        | PAGE_EXECUTE_READWRITE
                        | PAGE_EXECUTE_WRITECOPY)
                    != 0
        }

        /// A return address: in a loaded file's code, right after a call instruction (one with a fixed target must go to code too).
        fn is_return(&self, address: u32) -> bool {
            if !self.is_code(address) {
                return false;
            }
            let mut before = [0u8; 7];
            // SAFETY: reads into the buffer of the given size; a failed read leaves it unused.
            let read = unsafe {
                ReadProcessMemory(
                    self.handle,
                    address.wrapping_sub(7) as usize as *const _,
                    before.as_mut_ptr().cast(),
                    before.len(),
                    std::ptr::null_mut(),
                )
            };
            read != 0
                && match clean::call_before(&before) {
                    Some(Call::Indirect) => true,
                    Some(Call::Relative(by)) => self.is_code(address.wrapping_add_signed(by)),
                    None => false,
                }
        }
    }

    /// The dump of process `pid` in `path`, which exists only when it is complete (written as `<path>.part` first).
    /// Returns the game's own sentence about a refused file read, if its stacks hold one.
    pub fn write(pid: u32, path: &Path) -> io::Result<Option<String>> {
        let target = Target::open(pid)?;
        let raw = target.raw(FLAGS)?;
        let mut known = std::collections::HashMap::new();
        let clean = clean::rebuild(&raw, &mut |word| {
            *known.entry(word).or_insert_with(|| target.is_return(word))
        })
        .ok_or(io::ErrorKind::InvalidData)?;
        let part = path.with_extension("part");
        let done = std::fs::write(&part, clean).and_then(|()| std::fs::rename(&part, path));
        if done.is_err() {
            let _ = std::fs::remove_file(&part);
        }
        done.map(|()| super::refused::read(&raw))
    }
}

#[cfg(all(windows, target_arch = "x86"))]
fn main() -> std::process::ExitCode {
    use std::process::ExitCode;

    let mut args = std::env::args_os().skip(1);
    let (Some(pid), Some(path)) = (
        args.next().and_then(|a| a.to_str()?.parse::<u32>().ok()),
        args.next(),
    ) else {
        eprintln!("usage: hr_dump <pid> <file>");
        return ExitCode::from(2);
    };
    let started = std::time::Instant::now();
    match dump::write(pid, path.as_ref()) {
        Ok(refused) => {
            println!("{}", started.elapsed().as_millis());
            if let Some(refused) = refused {
                println!("{refused}");
            }
            ExitCode::SUCCESS
        }
        Err(e) => {
            eprintln!("{e}");
            ExitCode::FAILURE
        }
    }
}

/// The launcher ships the 32-bit build only.
#[cfg(not(all(windows, target_arch = "x86")))]
fn main() {}

#[cfg(all(test, windows, target_arch = "x86"))]
mod tests;
