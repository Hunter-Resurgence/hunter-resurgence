//! A stand-in for the game: exit code 0 when `hr_core.dll` was loaded before the exe's own code ran, else 3.
//! It imports `GetModuleHandleW` and `GetProcAddress`, as the game does, for the launcher's stub to find. An optional first argument is a file it
//! creates as soon as it runs.
//!
//! `hr_core_probe.exe closed <full path of hr_closed.dll>` is the release's check of the closed part it packs: it loads the file as `hr_core.dll` does and asks
//! for every awake fix without running one, prints `ran` and exits 0 when the file holds them all; any other result prints its state and exits non-zero.

use std::process::ExitCode;

#[cfg(all(windows, target_arch = "x86"))]
mod closed_check;

#[cfg(windows)]
fn main() -> ExitCode {
    use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress};

    let mut args = std::env::args_os().skip(1);
    let first = args.next();
    #[cfg(all(windows, target_arch = "x86"))]
    if let Some(mode) = first.as_deref().and_then(|a| a.to_str())
        && matches!(mode, closed_check::CHECK | closed_check::LOAD)
    {
        return closed_check::run(mode, args.next());
    }

    let name: Vec<u16> = "hr_core.dll\0".encode_utf16().collect();
    // SAFETY: a NUL-terminated name; the answer is only compared with null.
    let loaded = !unsafe { GetModuleHandleW(name.as_ptr()) }.is_null();
    if let Some(path) = first {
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
