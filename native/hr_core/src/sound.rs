//! What the sound device fix ([`crate::patches::sound_device`]) asks of Windows and the game's sound library.
//!
//! Two threads, with nothing in common but an id and a flag: the game's own opens devices through the library and never asks Windows; the watching thread asks Windows and never touches the library.

use crate::patches::sound_device::{Id, NO_DEVICE, NO_ID, Sound};
use core::ffi::{CStr, c_void};
use core::ptr::{null, null_mut};
use core::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Mutex, PoisonError};
use std::time::Duration;
use windows_sys::Win32::System::Com::{
    CLSCTX_INPROC_SERVER, CLSIDFromString, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx,
    CoTaskMemFree,
};
use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleA, GetProcAddress};
use windows_sys::Win32::System::SystemInformation::GetTickCount;
use windows_sys::core::GUID;

/// The real Windows and library.
pub struct Real;

/// The default device the watching thread saw last. The lock is held for the copy alone.
static CHOSEN: Mutex<Id> = Mutex::new(NO_ID);

type Handle = *mut c_void;
/// A function before its own form is given to it.
type Function = unsafe extern "system" fn() -> isize;

/// A function of a library the game has loaded.
fn function(library: &CStr, name: &CStr) -> Option<Function> {
    // SAFETY: two zero-terminated names; the game never unloads its sound library.
    unsafe {
        let module = GetModuleHandleA(library.as_ptr().cast());
        if module.is_null() {
            return None;
        }
        GetProcAddress(module, name.as_ptr().cast())
    }
}

impl Sound for Real {
    fn now(&self) -> u32 {
        // SAFETY: no preconditions.
        unsafe { GetTickCount() }
    }

    fn system(&self, events: u32) -> u32 {
        type GetSystemObject = unsafe extern "system" fn(Handle, *mut Handle) -> i32;
        let Some(f) = function(c"fmod_event.dll", c"FMOD_EventSystem_GetSystemObject") else {
            return 0;
        };
        let mut system = null_mut();
        // SAFETY: the function's documented form; `events` is what the game is about to update.
        let result = unsafe {
            core::mem::transmute::<Function, GetSystemObject>(f)(
                events as usize as Handle,
                &mut system,
            )
        };
        if result == 0 {
            system as usize as u32
        } else {
            0
        }
    }

    fn open(&self, system: u32, device: u32) -> i32 {
        type SetDriver = unsafe extern "system" fn(Handle, i32) -> i32;
        let Some(f) = function(c"fmodex.dll", c"FMOD_System_SetDriver") else {
            return NO_DEVICE;
        };
        // SAFETY: the function's documented form; the library knows its systems and refuses another.
        unsafe {
            core::mem::transmute::<Function, SetDriver>(f)(system as usize as Handle, device as i32)
        }
    }

    fn device(&self, system: u32, device: u32) -> Option<Id> {
        type GetDriverInfo = unsafe extern "system" fn(Handle, i32, *mut u8, i32, *mut Id) -> i32;
        let f = function(c"fmodex.dll", c"FMOD_System_GetDriverInfo")?;
        let mut id = NO_ID;
        // SAFETY: the function's documented form; no name is asked for.
        let result = unsafe {
            core::mem::transmute::<Function, GetDriverInfo>(f)(
                system as usize as Handle,
                device as i32,
                null_mut(),
                0,
                &mut id,
            )
        };
        (result == 0).then_some(id)
    }

    fn watch(&self, changed: &AtomicU32, playing: Id) {
        // SAFETY: it lies in the fix's page, which is never freed.
        let changed: &'static AtomicU32 = unsafe { &*core::ptr::from_ref(changed) };
        // without the thread the fix still moves the sound when a device goes away
        let _ = std::thread::Builder::new()
            .name("default sound device".into())
            .stack_size(1 << 18)
            .spawn(move || watch(changed, playing));
    }

    fn chosen(&self) -> Id {
        *CHOSEN.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

/// How often Windows is asked for the default device.
const EVERY: Duration = Duration::from_secs(1);

/// The watching thread: until the game ends.
fn watch(changed: &AtomicU32, playing: Id) {
    // SAFETY: this thread's own; it never ends, so nothing is given back.
    if unsafe { CoInitializeEx(null(), COINIT_MULTITHREADED as u32) } < 0 {
        return;
    }
    // unknown, as in a game started without a device: the default of now is no new one
    let mut last = if playing == NO_ID {
        default_device().unwrap_or(NO_ID)
    } else {
        playing
    };
    loop {
        // no device at all is no new default: the library tells of its loss
        if let Some(now) = default_device()
            && now != last
        {
            last = now;
            *CHOSEN.lock().unwrap_or_else(PoisonError::into_inner) = now;
            changed.store(1, Ordering::Release);
        }
        std::thread::sleep(EVERY);
    }
}

/// `MMDeviceEnumerator` and `IMMDeviceEnumerator`.
const ENUMERATOR: GUID = GUID::from_u128(0xBCDE_0395_E52F_467C_8E3D_C457_9291_692E);
const I_ENUMERATOR: GUID = GUID::from_u128(0xA956_64D2_9614_4F35_A746_DE8D_B636_17E6);

/// The head of a COM object: its functions.
type Object = *mut *const [usize; 6];

/// Windows' default device for sound (the output, in its normal role, as the library asks for it).
pub fn default_device() -> Option<Id> {
    type Release = unsafe extern "system" fn(Object) -> u32;
    type GetDefaultAudioEndpoint = unsafe extern "system" fn(Object, i32, i32, *mut Object) -> i32;
    type GetId = unsafe extern "system" fn(Object, *mut *mut u16) -> i32;
    const RELEASE: usize = 2;
    const GET_DEFAULT: usize = 4;
    const GET_ID: usize = 5;
    /// `eRender` and `eConsole`.
    const OUTPUT: i32 = 0;
    const NORMAL: i32 = 0;

    // SAFETY: the documented interfaces in the order of their functions; every object and the text are given back once, on this thread, which has COM.
    unsafe {
        let release = |object: Object| {
            core::mem::transmute::<usize, Release>((**object)[RELEASE])(object);
        };
        let mut devices: Object = null_mut();
        if CoCreateInstance(
            &ENUMERATOR,
            null_mut(),
            CLSCTX_INPROC_SERVER,
            &I_ENUMERATOR,
            (&raw mut devices).cast(),
        ) < 0
        {
            return None;
        }
        let mut device: Object = null_mut();
        let found = core::mem::transmute::<usize, GetDefaultAudioEndpoint>(
            (**devices)[GET_DEFAULT],
        )(devices, OUTPUT, NORMAL, &mut device);
        release(devices);
        if found < 0 {
            return None;
        }
        let mut name: *mut u16 = null_mut();
        let named = core::mem::transmute::<usize, GetId>((**device)[GET_ID])(device, &mut name);
        release(device);
        if named < 0 {
            return None;
        }
        let id = id(name);
        CoTaskMemFree(name.cast());
        id
    }
}

/// The library's id of a device in Windows' name for it, `{0.0.0.00000000}.{the id}`.
///
/// # Safety
/// `name` is zero-terminated.
unsafe fn id(name: *const u16) -> Option<Id> {
    // SAFETY: read up to the zero; what follows the last brace is zero-terminated too.
    unsafe {
        let start = (0..)
            .map(|n| name.add(n))
            .take_while(|c| **c != 0)
            .filter(|c| **c == u16::from(b'{'))
            .last()?;
        let mut id = GUID::from_u128(0);
        (CLSIDFromString(start, &mut id) >= 0).then(|| core::mem::transmute::<GUID, Id>(id))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_id_is_the_last_part_of_the_name() {
        let id = |name: &str| {
            let name: Vec<u16> = name.encode_utf16().chain([0]).collect();
            // SAFETY: zero-terminated.
            unsafe { id(name.as_ptr()) }
        };
        assert_eq!(
            Some([0x0123_4567, 0xCDEF_89AB, 0x6745_2301, 0xEFCD_AB89]),
            id("{0.0.0.00000000}.{01234567-89ab-cdef-0123-456789abcdef}")
        );
        for other in ["", "speakers", "{0.0.0.00000000}.{speakers}"] {
            assert_eq!(None, id(other));
        }
    }
}
