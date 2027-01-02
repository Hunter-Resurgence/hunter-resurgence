//! The work behind the window, on its own thread: download, check, start, tidy up.

use crate::Config;
use crate::download::{Download, End, Failure, Gate, Phase, Progress, disk_failure, remove};
use crate::http::Url;
use crate::signature;
use std::hash::{BuildHasher, Hasher, RandomState};
use std::os::windows::io::AsRawHandle;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};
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
    /// This run made the folder. The download itself is locked while it runs.
    made: Arc<AtomicBool>,
}

impl Work {
    pub fn new(config: Config) -> Work {
        // A folder of this run, with a name nobody can prepare. A program of the same player can still put a DLL beside the Setup, as beside any download he opens; without administrator rights that gains it nothing.
        let random = RandomState::new().build_hasher().finish();
        let name = format!("{FOLDER}{random:016x}");
        let folder = std::env::temp_dir().join(name);
        let download = Download::new(folder.clone());
        Work {
            config,
            gate: Gate::default(),
            status: Mutex::new(Status::Connecting),
            made: download.made(),
            download: Mutex::new(download),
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
        !self.made.load(Ordering::SeqCst) || remove(&self.folder)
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

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs::{self, OpenOptions};
    use std::os::windows::fs::OpenOptionsExt;
    use std::time::SystemTime;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_WRITE_ATTRIBUTES,
    };

    #[test]
    fn only_old_leftovers_of_other_runs_are_deleted() {
        let temp = std::env::temp_dir().join(format!("installer-tidy-{}", std::process::id()));
        let folder = |name: &str, hours: u64| {
            let path = temp.join(name);
            fs::create_dir_all(&path).unwrap();
            fs::write(path.join("part"), "part").unwrap();
            let changed = SystemTime::now() - Duration::from_secs(hours * 60 * 60);
            OpenOptions::new()
                .access_mode(FILE_WRITE_ATTRIBUTES)
                .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
                .open(&path)
                .and_then(|open| open.set_modified(changed))
                .unwrap();
            path
        };
        let leftover = folder(&format!("{FOLDER}1"), 25);
        let own = folder(&format!("{FOLDER}2"), 25);
        let running = folder(&format!("{FOLDER}3"), 23);
        let foreign = folder("Somebody-Else", 25);

        tidy(&temp, &own);

        let stays = [&leftover, &own, &running, &foreign].map(|path| path.exists());
        fs::remove_dir_all(&temp).unwrap();
        assert_eq!(stays, [false, true, true, true]);
    }

    #[test]
    fn a_folder_this_run_did_not_make_is_not_deleted() {
        let work = Work::new(Config {
            setup: "https://example.com/Setup.exe",
            page: "",
            publisher: None,
            setup_args: Vec::new(),
            texts: crate::texts::of("en").unwrap(),
        });
        fs::create_dir(&work.folder).unwrap();
        assert!(work.clean());
        // fails when `clean` has deleted it
        fs::remove_dir(&work.folder).unwrap();
    }
}
