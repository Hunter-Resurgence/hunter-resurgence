//! The launcher's fixes of the game, done in the game's own process, and the host of an optional second DLL and signed payload (docs/hr-core.md).

pub mod block;
pub mod closed;
pub mod game;
#[cfg(all(windows, target_arch = "x86"))]
pub mod inproc;
pub mod patches;
pub mod payload;
#[cfg(windows)]
pub mod sound;
pub mod tag;

#[cfg(test)]
pub mod fake;

/// Exported only by a build with a payload key (`build.rs`): the launcher finds the name in the DLL's export table to learn that the DLL accepts payloads.
#[cfg(all(hr_payload_keyed, feature = "exports"))]
#[unsafe(no_mangle)]
pub extern "C" fn payload_keyed() {}

/// Exported only by a build that expects a closed part (`closed::BUILD`): the launcher finds the name in the DLL's export table and only then looks for the file.
#[cfg(all(hr_closed_expected, feature = "exports"))]
#[unsafe(no_mangle)]
pub extern "C" fn closed_expected() {}

#[cfg(test)]
#[test]
fn exports_payload_keyed_only_with_a_key() {
    assert_eq!(cfg!(hr_payload_keyed), payload::KEY.is_some());
}

/// The exports of `hr_core.dll`. The closed part builds on this crate with the `exports` feature off, so that its DLL has none of them.
#[cfg(all(windows, target_arch = "x86", feature = "exports"))]
mod exports {
    use crate::block::{self, LaunchBlock, Line, flags, go, status};
    use crate::game::Game;
    use crate::inproc::InProcGame;
    use crate::patches::{self, Direct, Start};
    use crate::{closed, payload, tag};
    use core::sync::atomic::{Ordering, fence};
    use std::ffi::OsString;
    use std::os::windows::ffi::{OsStrExt, OsStringExt};
    use std::path::PathBuf;
    use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
    use windows_sys::Win32::System::LibraryLoader::{
        GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        GetModuleFileNameW, GetModuleHandleExW,
    };
    use windows_sys::Win32::System::Threading::{ExitProcess, Sleep};

    /// Called by the stub at the exe's entry point: applies the fixes, runs the closed part and the payload, reports into the block, waits for the launcher's
    /// `go`, puts the entry's bytes back and returns, so the stub goes on to the game's own entry. When the game must not run, it never returns: it waits for
    /// the launcher to end the game, or ends it itself once the launcher is gone.
    ///
    /// # Safety
    /// `block` is the launch block the launcher wrote; while `init` runs, the launcher changes only its `go`.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn init(block: *mut LaunchBlock) {
        if block.is_null() {
            exit();
        }
        let shared = Shared(block);
        // SAFETY: see the contract above; `go` is read on its own, volatile.
        let snap = unsafe { block.read_volatile() };
        if snap.magic != block::MAGIC || snap.abi != block::ABI {
            shared.fail(status::LOAD_FAILED);
        }
        shared.set_status(status::RUNNING);

        let canonical = text(&snap.canonical, snap.canonical_len);
        let host = text(&snap.host, snap.host_len);
        // SAFETY: the launcher wrote the list, if any, before the game ran.
        let skip = unsafe { snap.skip_list() };
        let content = if snap.flags & flags::NO_CONTENT != 0 {
            Ok(None)
        } else {
            patches::content_folder::resolve(
                patches::content_folder::local_app_data(),
                snap.flags & flags::STAGING != 0,
            )
        };
        let start = Start {
            direct: (snap.flags & flags::DIRECT != 0).then_some(Direct {
                canonical: &canonical,
                host: &host,
            }),
            frameless: snap.flags & flags::FRAMELESS != 0,
            compression: snap.flags & flags::COMPRESSION != 0,
            reporter_off: snap.flags & flags::REPORTER_OFF != 0,
            dlls_clean: snap.flags & flags::DLLS_CLEAN != 0,
            buffered: patches::file_buffering::needed(&content),
            content,
            antler_colour: snap.flags & flags::NO_ANTLER_COLOUR == 0,
            no_day_end: snap.flags & flags::NO_DAY_END != 0,
            skip: &skip,
        };
        let mut game = InProcGame::new(snap.entry, &snap.entry_bytes[..5]);
        if !patches::apply_all(&mut game, &start, &mut |id, line| shared.report(id, line)) {
            shared.fail(status::REFUSED);
        }
        if let Some(build) = closed::BUILD.filter(|_| snap.flags & flags::CLOSED != 0) {
            run_closed(&shared, build);
        }
        if snap.payload != 0 && snap.payload_len > 0 {
            run_payload(&shared, &snap, &mut game);
        }

        shared.set_status(status::DONE);
        if !wait_for(|| shared.go() == go::RUN) {
            exit();
        }
        let entry = game
            .read(snap.entry, 5)
            .unwrap_or_else(|| snap.entry_bytes[..5].to_vec());
        if !game.write(snap.entry, &entry) {
            exit();
        }
    }

    /// The closed part ([`closed`]), after the public fixes and before the payload; the report's `closed` line says how it went. The block says it runs from
    /// before its load until it has returned, and the launcher answers both marks before anything goes on: so it knows whether a game that ended or stopped
    /// answering did so inside it.
    fn run_closed(shared: &Shared, build: &str) {
        let Some(path) = closed_path() else {
            return shared.report("closed", Line::Off);
        };
        shared.mark(status::CLOSED, go::CLOSED_SEEN);
        // SAFETY: the block is this process's, and only this thread writes it.
        let outcome = unsafe { closed::load(&path, shared.0, &closed::awake(), build) };
        shared.mark(status::CLOSED_ENDED, go::CLOSED_ENDED_SEEN);
        shared.set_status(status::RUNNING);
        match outcome {
            Ok(()) => shared.report("closed", Line::Applied),
            Err(why) => shared.report("closed", Line::NotApplied(&why)),
        }
    }

    /// `hr_closed.dll` in this DLL's own folder, full and zero-terminated; `None` when it is not there. Any other trouble with it is the load's to report.
    fn closed_path() -> Option<Vec<u16>> {
        let mut module = core::ptr::null_mut();
        let mut buffer = [0u16; 1024];
        // SAFETY: the address asked about is this function's, so the module is this DLL and stays loaded; the buffer's length is passed with it.
        let len = unsafe {
            if GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS
                    | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                closed_path as fn() -> Option<Vec<u16>> as *const u16,
                &mut module,
            ) == 0
            {
                return None;
            }
            GetModuleFileNameW(module, buffer.as_mut_ptr(), buffer.len() as u32) as usize
        };
        if len == 0 || len >= buffer.len() {
            return None;
        }
        let path = PathBuf::from(OsString::from_wide(&buffer[..len])).with_file_name(closed::DLL);
        if path.try_exists().is_ok_and(|there| !there) {
            return None;
        }
        Some(path.as_os_str().encode_wide().chain([0]).collect())
    }

    fn run_payload(shared: &Shared, snap: &LaunchBlock, game: &mut InProcGame) {
        // SAFETY: the launcher wrote `payload_len` bytes at `payload` in this process. Copied, so that wiping the original below is not a write behind a live reference.
        let blob = unsafe {
            core::slice::from_raw_parts(
                snap.payload as usize as *const u8,
                snap.payload_len as usize,
            )
        }
        .to_vec();
        let len = blob.len();
        let now = match snap.now {
            0 => SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map_or(0, |d| d.as_secs()),
            now => now,
        };
        let trust = payload::Trust {
            key: payload::KEY.as_ref(),
            min_version: payload::MIN_VERSION,
            now,
        };
        let context = tag::context(shared.0 as usize as u32, game.image());
        let ended = payload::run(
            &blob,
            &trust,
            exe_sha256,
            || {
                game.write(snap.payload, &vec![0; len]);
            },
            &context,
            &mut |line| shared.report("payload", line),
        );
        if let Some(end) = ended {
            shared.fail(end);
        }
    }

    /// The block, shared with the launcher, which reads `status` and the report and writes `go` from its own process.
    struct Shared(*mut LaunchBlock);

    impl Shared {
        fn set_status(&self, value: u32) {
            fence(Ordering::Release);
            // SAFETY: the block stays valid while the game runs.
            unsafe { (&raw mut (*self.0).status).write_volatile(value) }
        }

        fn go(&self) -> u32 {
            // SAFETY: as in `set_status`.
            unsafe { (&raw const (*self.0).go).read_volatile() }
        }

        /// Sets `status` and waits until the launcher says in `go` that it has seen it.
        fn mark(&self, status: u32, seen: u32) {
            self.set_status(status);
            if !wait_for(|| self.go() == seen) {
                exit();
            }
        }

        /// Appends the line to the launcher's buffer; a line that does not fit whole is dropped.
        fn report(&self, id: &str, outcome: Line) {
            // SAFETY: as in `set_status`; the launcher's buffer holds `report_cap` bytes at `report`, and only `init`'s thread writes it.
            unsafe { block::append(self.0, id, outcome) }
        }

        /// Tells the launcher the game must not run, and waits for it to end the game.
        fn fail(&self, value: u32) -> ! {
            self.set_status(value);
            wait_for(|| false);
            exit()
        }
    }

    /// How long the game waits for the launcher before taking it for gone.
    const LAUNCHER_GONE: Duration = Duration::from_secs(120);

    /// True once `done`; false when the launcher did not get there in time.
    fn wait_for(done: impl Fn() -> bool) -> bool {
        let started = Instant::now();
        while !done() {
            if started.elapsed() >= LAUNCHER_GONE {
                return false;
            }
            // SAFETY: no preconditions.
            unsafe { Sleep(1) };
        }
        true
    }

    fn exit() -> ! {
        // SAFETY: ends the game; nothing of it ran yet.
        unsafe { ExitProcess(1) }
    }

    fn text(bytes: &[u8], len: u8) -> String {
        String::from_utf8_lossy(&bytes[..usize::from(len).min(bytes.len())]).into_owned()
    }

    /// The SHA-256 of the exe's file (`current_exe` is `GetModuleFileNameW` of the exe).
    fn exe_sha256() -> Option<[u8; 32]> {
        use sha2::{Digest, Sha256};
        use std::io::{ErrorKind, Read};

        let mut file = std::fs::File::open(std::env::current_exe().ok()?).ok()?;
        let mut hasher = Sha256::new();
        let mut buffer = vec![0u8; 1 << 16];
        loop {
            match file.read(&mut buffer) {
                Ok(0) => break,
                Ok(n) => hasher.update(&buffer[..n]),
                Err(e) if e.kind() == ErrorKind::Interrupted => {}
                Err(_) => return None,
            }
        }
        Some(hasher.finalize().into())
    }
}
