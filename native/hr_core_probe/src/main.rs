//! A stand-in for the game: exit code 0 when `hr_core.dll` was loaded before the exe's own code ran, else 3.
//! It imports `GetModuleHandleW` and `GetProcAddress`, as the game does, for the launcher's stub to find. An optional first argument is a file it
//! creates as soon as it runs.

use std::process::ExitCode;

#[cfg(windows)]
fn main() -> ExitCode {
    use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress};

    let name: Vec<u16> = "hr_core.dll\0".encode_utf16().collect();
    // SAFETY: a NUL-terminated name; the answer is only compared with null.
    let loaded = !unsafe { GetModuleHandleW(name.as_ptr()) }.is_null();
    if let Some(path) = std::env::args_os().nth(1) {
        let _ = std::fs::File::create(path);
    }
    let kernel32: Vec<u16> = "kernel32.dll\0".encode_utf16().collect();
    // SAFETY: NUL-terminated names; the address is not called.
    let found = unsafe {
        GetProcAddress(
            GetModuleHandleW(kernel32.as_ptr()),
            c"LoadLibraryW".as_ptr().cast(),
        )
    };
    std::hint::black_box(found);
    if loaded {
        ExitCode::SUCCESS
    } else {
        ExitCode::from(3)
    }
}

#[cfg(not(windows))]
fn main() -> ExitCode {
    ExitCode::from(3)
}
