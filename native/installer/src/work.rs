//! The work behind the window, on its own thread: download, check, start, tidy up.

use crate::Config;
use crate::download::{Download, End, Failure, Gate, Phase, Progress, disk_failure, remove};
use crate::http::Url;
use crate::signature;
use std::hash::{BuildHasher, Hasher, RandomState};
use std::os::windows::io::AsRawHandle;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::{Mutex, MutexGuard};
use std::time::Duration;
use windows_sys::Win32::System::Threading::WaitForInputIdle;
use windows_sys::Win32::UI::WindowsAndMessaging::AllowSetForegroundWindow;

/// How a run's folder in the temp folder starts.
const FOLDER: &str = "HunterResurgence-Installer-";

#[derive(Clone)]
pub enum Status {
    Connecting,
    Downloading(Progress),
    Checking(Progress),
    Starting,
    /// The Setup has its own window now.
    Started,
    Failed(Failure),
}

pub struct Work {
    pub config: Config,
    pub gate: Gate,
    status: Mutex<Status>,
    download: Mutex<Download>,
    folder: PathBuf,
}

impl Work {
    pub fn new(config: Config) -> Work {
        // A folder of this run, with a name nobody can prepare. A program of the same player can still put a DLL beside the Setup, as beside any download he opens; without administrator rights that gains it nothing.
        let random = RandomState::new().build_hasher().finish();
        let name = format!("{FOLDER}{random:016x}");
        let folder = std::env::temp_dir().join(name);
        Work {
            config,
            gate: Gate::default(),
            status: Mutex::new(Status::Connecting),
            download: Mutex::new(Download::new(folder.clone())),
            folder,
        }
    }

    pub fn status(&self) -> Status {
        lock(&self.status).clone()
    }

    pub fn set(&self, status: Status) {
        *lock(&self.status) = status;
    }

    /// Until the Setup has ended or something failed.
    pub fn run(&self) {
        if let Err(End::Failed(failure)) = self.install() {
            self.set(Status::Failed(failure));
        }
    }

    fn install(&self) -> Result<(), End> {
        tidy(&std::env::temp_dir(), &self.folder);
        let mut download = lock(&self.download);
        let setup = Url::parse(self.config.setup).expect("a fixed address");
        download.run(&setup, &self.gate, &|progress| {
            self.set(Status::Downloading(progress.clone()));
        })?;

        self.set(Status::Checking(download.progress().clone()));
        // open until the Setup has ended: from the check on nobody can change or replace the file
        let file = download.lock().inspect_err(|_| download.reset())?;
        if let Err(why) = signature::check(&file, &download.path(), self.config.publisher.as_ref())
        {
            drop(file);
            download.reset();
            return Err(Failure::Refused(why).into());
        }

        if !self.gate.pass(Phase::Starting) {
            return Err(End::Cancelled);
        }
        self.set(Status::Starting);
        let child = signature::real_path(&file)
            .and_then(|path| Command::new(path).args(&self.config.setup_args).spawn());
        let mut child = match child {
            Ok(child) => child,
            Err(e) => {
                drop(file);
                download.reset();
                self.gate.reopen();
                return Err(disk_failure(&e, 0).into());
            }
        };
        unsafe {
            // this window was in front: the Setup's may come to the front after it
            AllowSetForegroundWindow(child.id());
            WaitForInputIdle(child.as_raw_handle(), 10_000);
        }
        self.set(Status::Started);
        let _ = child.wait();
        drop(file);
        download.reset();
        Ok(())
    }

    /// Deletes what a cancelled download left; false while the check still holds the file.
    pub fn clean(&self) -> bool {
        remove(&self.folder)
    }
}

/// Deletes what an earlier run left when the PC was switched off in the middle. Only after a day: another installer may be running now. Never `own`: Continue may come a day later and needs its part.
fn tidy(temp: &Path, own: &Path) {
    let day = Duration::from_secs(24 * 60 * 60);
    for entry in std::fs::read_dir(temp).into_iter().flatten().flatten() {
        let old = || Some(entry.metadata().ok()?.modified().ok()?.elapsed().ok()? > day);
        let path = entry.path();
        let ours = entry.file_name().to_string_lossy().starts_with(FOLDER) && path != own;
        if ours && old() == Some(true) {
            remove(&path);
        }
    }
}

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().expect("a panic ends the program")
}
