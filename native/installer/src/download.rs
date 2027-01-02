//! The download of the newest Setup: follows the fixed address to the newest release's file, continues a broken download and says in the player's terms why it failed.

use crate::http::{Session, Url};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Seek, Write};
use std::os::windows::fs::OpenOptionsExt;
use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU8, Ordering};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{
    ERROR_DISK_FULL, ERROR_DISK_QUOTA_EXCEEDED, ERROR_HANDLE_DISK_FULL, ERROR_SHARING_VIOLATION,
};
use windows_sys::Win32::Networking::WinHttp::{
    ERROR_WINHTTP_CONNECTION_ERROR, ERROR_WINHTTP_INVALID_SERVER_RESPONSE,
};
use windows_sys::Win32::Networking::WinInet::InternetGetConnectedState;
use windows_sys::Win32::Storage::FileSystem::{FILE_SHARE_DELETE, FILE_SHARE_READ};

/// The name the player sees in Windows' own messages.
const FILE: &str = "HunterResurgence-win-Setup.exe";
/// Before each further attempt; an attempt that brought new bytes starts the count again.
const WAITS: [Duration; 3] = [
    Duration::from_secs(1),
    Duration::from_secs(3),
    Duration::from_secs(6),
];
/// Long enough for two attempts: a firewall that drops everything takes 15 seconds for each.
const PATIENCE: Duration = Duration::from_secs(30);

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Failure {
    /// Windows has no network connection.
    Offline,
    /// GitHub does not answer, or not with the file. The code is WinHTTP's or the HTTP status.
    Unreachable(u32),
    /// The connection broke after a part had arrived, which is kept.
    Broken(u32),
    /// The bytes the whole file needs.
    DiskFull(u64),
    /// Windows or a security program refused to save, open or start the file.
    Blocked(u32),
    /// Not validly signed, or not by us; the detail for a problem report.
    Refused(String),
}

/// Why the work ended early.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum End {
    /// The player closed the window.
    Cancelled,
    Failed(Failure),
}

impl From<Failure> for End {
    fn from(failure: Failure) -> Self {
        End::Failed(failure)
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum Phase {
    Working,
    Cancelled,
    /// The Setup is being started: too late to cancel.
    Starting,
}

/// Cancelling and starting the Setup exclude each other: whichever comes first wins.
pub struct Gate(AtomicU8);

impl Default for Gate {
    fn default() -> Self {
        Gate(AtomicU8::new(Phase::Working as u8))
    }
}

impl Gate {
    /// Goes from working to `next`; false when the other one was first.
    pub fn pass(&self, next: Phase) -> bool {
        self.0
            .compare_exchange(
                Phase::Working as u8,
                next as u8,
                Ordering::SeqCst,
                Ordering::SeqCst,
            )
            .is_ok()
    }

    /// The start failed: the window works again.
    pub fn reopen(&self) {
        self.0.store(Phase::Working as u8, Ordering::SeqCst);
    }

    pub fn cancelled(&self) -> bool {
        self.0.load(Ordering::SeqCst) == Phase::Cancelled as u8
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Progress {
    /// The release's version (0.83.0), when the address names it.
    pub version: Option<String>,
    pub received: u64,
    pub total: u64,
}

pub struct Download {
    folder: PathBuf,
    /// This download made the folder, so it may be deleted.
    made: Arc<AtomicBool>,
    /// Open while the download is unfinished.
    file: Option<File>,
    /// Names the content the received bytes belong to: only the same content is continued.
    etag: Option<String>,
    progress: Progress,
    /// No further attempt after this long without a byte.
    pub patience: Duration,
}

enum Stop {
    /// Worth another attempt.
    Again(u32),
    Final(End),
}

impl<T: Into<End>> From<T> for Stop {
    fn from(end: T) -> Self {
        Stop::Final(end.into())
    }
}

impl Download {
    /// Into `folder`, which is this download's own.
    pub fn new(folder: PathBuf) -> Download {
        Download {
            folder,
            made: Arc::default(),
            file: None,
            etag: None,
            progress: Progress::default(),
            patience: PATIENCE,
        }
    }

    pub fn path(&self) -> PathBuf {
        self.folder.join(FILE)
    }

    /// Whether the folder is this download's; readable while the download runs.
    pub fn made(&self) -> Arc<AtomicBool> {
        self.made.clone()
    }

    pub fn progress(&self) -> &Progress {
        &self.progress
    }

    /// Downloads what is still missing. After `Broken` the next call continues.
    pub fn run(&mut self, setup: &Url, gate: &Gate, report: &dyn Fn(&Progress)) -> Result<(), End> {
        let mut failed = 0;
        let mut last_byte = Instant::now();
        loop {
            let before = self.progress.received;
            let code = match self.attempt(setup, gate, report) {
                Ok(()) => return Ok(()),
                Err(Stop::Final(end)) => return Err(end),
                Err(Stop::Again(code)) => code,
            };
            if self.progress.received > before {
                failed = 0;
                last_byte = Instant::now();
            }
            let offline = !online();
            // without a network there is nothing to wait for; a short gap during the download is worth the attempts
            let nothing = self.progress.received == 0;
            if failed == WAITS.len() || nothing && (offline || last_byte.elapsed() > self.patience)
            {
                return Err(if offline {
                    Failure::Offline
                } else if self.progress.received > 0 {
                    Failure::Broken(code)
                } else {
                    Failure::Unreachable(code)
                }
                .into());
            }
            let mut left = WAITS[failed];
            failed += 1;
            while !left.is_zero() {
                if gate.cancelled() {
                    return Err(End::Cancelled);
                }
                let step = left.min(Duration::from_millis(100));
                std::thread::sleep(step);
                left -= step;
            }
        }
    }

    fn attempt(
        &mut self,
        setup: &Url,
        gate: &Gate,
        report: &dyn Fn(&Progress),
    ) -> Result<(), Stop> {
        let session = Session::new().map_err(Stop::Again)?;
        // If-Range: another content than the one begun (a release came out meanwhile) is sent whole
        let resume = match &self.etag {
            Some(etag) if self.file.is_some() && self.progress.received > 0 => format!(
                "Range: bytes={}-\r\nIf-Range: {etag}",
                self.progress.received
            ),
            _ => String::new(),
        };
        let mut url = setup.clone();
        let mut version = None;
        for _ in 0..10 {
            if gate.cancelled() {
                return Err(End::Cancelled.into());
            }
            let mut response = session.get(&url, &resume).map_err(Stop::Again)?;
            match response.status {
                301 | 302 | 303 | 307 | 308 => {
                    let next = response
                        .header("Location")
                        // the host is GitHub's choice and has changed before, so it is not pinned; https is
                        .and_then(|l| url.join(&l))
                        .ok_or(Failure::Unreachable(ERROR_WINHTTP_INVALID_SERVER_RESPONSE))?;
                    version = version_of(&next.path).or(version);
                    url = next;
                    continue;
                }
                200 => {
                    let total = response
                        .header("Content-Length")
                        .and_then(|l| l.parse().ok())
                        .ok_or(Failure::Unreachable(ERROR_WINHTTP_INVALID_SERVER_RESPONSE))?;
                    self.begin(total, response.header("ETag"), version)?;
                }
                206 if !resume.is_empty()
                    && response.header("Content-Range")
                        == Some(format!(
                            "bytes {}-{}/{}",
                            self.progress.received,
                            self.progress.total - 1,
                            self.progress.total
                        )) => {}
                // the part does not fit any more: from the start
                206 | 416 => {
                    self.reset();
                    return Err(Stop::Again(response.status));
                }
                408 | 429 | 500.. => return Err(Stop::Again(response.status)),
                status => return Err(Failure::Unreachable(status).into()),
            }
            return self.receive(&mut response, gate, report);
        }
        Err(Failure::Unreachable(ERROR_WINHTTP_INVALID_SERVER_RESPONSE).into())
    }

    /// An empty file of the whole size: a full disk shows now, not near the end of a long download.
    fn begin(
        &mut self,
        total: u64,
        etag: Option<String>,
        version: Option<String>,
    ) -> Result<(), Failure> {
        self.reset();
        self.progress = Progress {
            version,
            received: 0,
            total,
        };
        // it goes back to the server in `If-Range`, which knows only the quoted form (not `W/"..."`)
        self.etag = etag.filter(|e| e.starts_with('"') && e.bytes().all(|b| b.is_ascii_graphic()));
        let blocked = |e| disk_failure(&e, total);
        // both new: a folder or a link that somebody else put there is not used
        fs::create_dir(&self.folder).map_err(blocked)?;
        self.made.store(true, Ordering::SeqCst);
        let file = OpenOptions::new()
            .write(true)
            .create_new(true)
            // deletable, so that a cancelled download can be removed while a read still waits for the network
            .share_mode(FILE_SHARE_READ | FILE_SHARE_DELETE)
            .open(self.path())
            .map_err(blocked)?;
        file.set_len(total).map_err(blocked)?;
        self.file = Some(file);
        Ok(())
    }

    fn receive(
        &mut self,
        response: &mut crate::http::Response,
        gate: &Gate,
        report: &dyn Fn(&Progress),
    ) -> Result<(), Stop> {
        let total = self.progress.total;
        let file = self.file.as_mut().expect("begin opened it");
        file.seek(io::SeekFrom::Start(self.progress.received))
            .map_err(|e| disk_failure(&e, total))?;
        let mut buffer = vec![0u8; 32 * 1024];
        report(&self.progress);
        while self.progress.received < total {
            // never past the total, however much the server sends
            let left = (total - self.progress.received).min(buffer.len() as u64) as usize;
            let read = response.read(&mut buffer[..left]).map_err(Stop::Again)?;
            if gate.cancelled() {
                return Err(End::Cancelled.into());
            }
            if read == 0 {
                return Err(Stop::Again(ERROR_WINHTTP_CONNECTION_ERROR));
            }
            file.write_all(&buffer[..read])
                .map_err(|e| disk_failure(&e, total))?;
            self.progress.received += read as u64;
            report(&self.progress);
        }
        self.file = None;
        Ok(())
    }

    /// Opens the finished file so that nobody can write, rename or delete it until the handle is closed. What is checked through this handle is what starts.
    pub fn lock(&mut self) -> Result<File, Failure> {
        self.file = None;
        let mut tries = 20;
        loop {
            let file = OpenOptions::new()
                .read(true)
                .share_mode(FILE_SHARE_READ)
                .open(self.path());
            match file {
                // a virus scanner often looks at a new file first: no reason to download it again
                Err(e) if tries > 0 && e.raw_os_error() == Some(ERROR_SHARING_VIOLATION as i32) => {
                    tries -= 1;
                    std::thread::sleep(Duration::from_millis(250));
                }
                file => return file.map_err(|e| disk_failure(&e, self.progress.total)),
            }
        }
    }

    /// Forgets and deletes what was downloaded.
    pub fn reset(&mut self) {
        self.file = None;
        self.etag = None;
        self.progress = Progress::default();
        // stays set when something still holds the file: closing the window tries again
        if self.made.load(Ordering::SeqCst) && remove(&self.folder) {
            self.made.store(false, Ordering::SeqCst);
        }
    }
}

/// Deletes a download's folder; false when it is still there.
///
/// Not `remove_file` and `remove_dir`: on Windows 10 1809 a file that a cancelled download still has open keeps its name until it is closed, and its folder stayed. `remove_dir_all` takes the name away at once.
pub fn remove(folder: &std::path::Path) -> bool {
    fs::remove_dir_all(folder).is_ok() || !folder.exists()
}

pub fn disk_failure(error: &io::Error, total: u64) -> Failure {
    let code = error.raw_os_error().unwrap_or_default() as u32;
    match code {
        ERROR_DISK_FULL | ERROR_HANDLE_DISK_FULL | ERROR_DISK_QUOTA_EXCEEDED => {
            Failure::DiskFull(total)
        }
        _ => Failure::Blocked(code),
    }
}

/// The version in a release file's address, `/<owner>/<repo>/releases/download/v<version>/<file>`. Only shown: an address of another form works too.
fn version_of(path: &str) -> Option<String> {
    let (_, rest) = path.split_once("/releases/download/v")?;
    let (version, _) = rest.split_once('/')?;
    let plain = version.len() <= 20 && version.bytes().all(|b| b.is_ascii_digit() || b == b'.');
    plain.then(|| version.into())
}

/// Whether Windows has any network connection. It cannot tell whether the internet is behind it.
fn online() -> bool {
    let mut kind = 0;
    unsafe { InternetGetConnectedState(&mut kind, 0) != 0 }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_version_is_the_release_the_address_names() {
        let of = |path| version_of(path);
        assert_eq!(
            of("/o/r/releases/download/v0.83.0/HunterResurgence-win-Setup.exe").as_deref(),
            Some("0.83.0")
        );
        assert_eq!(of("/o/r/releases/latest/download/x.exe"), None);
        assert_eq!(of("/o/r/releases/download/v<b>/x.exe"), None);
    }

    #[test]
    fn cancelling_and_starting_exclude_each_other() {
        let gate = Gate::default();
        assert!(gate.pass(Phase::Starting));
        assert!(!gate.pass(Phase::Cancelled) && !gate.cancelled());
        gate.reopen();
        assert!(gate.pass(Phase::Cancelled));
        assert!(!gate.pass(Phase::Starting) && gate.cancelled());
    }
}
