//! The small installer: downloads the Setup of the newest launcher release, checks who signed it and starts it. Its file stays the same over many launcher releases.

pub mod download;
pub mod http;
pub mod signature;
pub mod texts;
mod window;
mod work;

pub use signature::Publisher;

pub struct Config {
    /// The fixed address of the newest Setup. An https address is never followed to one that is not.
    pub setup: &'static str,
    /// The download page every error offers.
    pub page: &'static str,
    /// Whose Setup is started; `None` (a build without a publisher): none is.
    pub publisher: Option<Publisher>,
    pub setup_args: Vec<String>,
    pub texts: &'static texts::Texts,
}

/// Shows the window and does the work. The exit code: 0 when the Setup was started.
pub fn run(config: Config) -> i32 {
    use windows_sys::Win32::System::LibraryLoader::{
        LOAD_LIBRARY_SEARCH_SYSTEM32, SetDefaultDllDirectories,
    };
    // what Windows' own DLLs load later comes from System32 too, not from the Downloads folder (build.rs has the same for the exe's imports)
    unsafe { SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32) };
    window::show(config)
}

/// A nul-terminated UTF-16 string for Windows.
fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain([0]).collect()
}
