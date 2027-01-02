//! The optional second DLL, `hr_closed.dll`, beside `hr_core.dll` (docs/hr-core.md). Its source is not in this repository; this module is all the two share: the
//! one export and what it is handed, the list of the fixes that are its own, their run and, on Windows, the load. The game never needs the file: every fix of
//! [`crate::patches::apply_all`] is applied without it, and no fix is in both.

use crate::block::{LaunchBlock, Line};
use crate::game::Outcome;

include!(concat!(env!("OUT_DIR"), "/closed_build.rs"));

/// The file's name.
pub const DLL: &str = "hr_closed.dll";

/// The version of what `closed_run` is handed ([`Call`]), of the launch block and of the report's lines. Raised when one of them changes.
pub const ABI: u32 = 1;

/// The ids of the fixes that are the closed part's: `apply_all` leaves them out and `closed_run` applies them.
pub const AWAKE: &[&str] = &[
    "rabbit_sound",
    "coat_table",
    "dog_answer",
    "cupid_arrow",
    "built_in_sight",
    "dog_in_blind",
    "dog_refusal",
    "help_hint",
    "confirm_score",
    "rack_draw",
    "pellet_organs",
    "hit_part",
    "lodge_join",
    "lodge_flag",
    "lodge_visibility",
    "spawn_fuel",
    "tent_lodge_access",
    "lost_track",
    "track_jam",
    "track_pictures",
    "hint_places",
    "shot_scale",
    "small_turns",
    "decoy_message",
    "stand_outline",
    "left_player",
    "overheating",
    "dog_stay",
    "frameless_start",
    "guest_clock",
    "sound_device",
    "screen_ratio",
    "track_pick",
    "collectable_pick",
    "predator_self",
    "lodge_recount",
    "keep_tracks",
    "dead_bodies",
    "guest_calls",
    "flock_air",
    "goose_flocks",
    "flock_two",
    "reindeer_herds",
    "species_slots",
    "species_kin",
    "antler_location",
    "content_folder",
    "own_texts",
    "carcass_feeding",
    "scope_shape",
    "scope_frame",
    "photo_click",
    "item_sound",
];

/// Whether the fix `id` is the closed part's.
pub fn is_awake(id: &str) -> bool {
    AWAKE.contains(&id) || TEST_AWAKE.contains(&id)
}

/// The first version of the closed file that holds every fix of [`AWAKE`]: raised with each fix that moves into it.
#[cfg(feature = "lock-check")]
const FIRST_WITH_AWAKE: u32 = 6;

// ci's and the release's check (`cargo check -p hr_core --features lock-check`), no part of any build: a release must not leave a fix to a file it does not pack
#[cfg(feature = "lock-check")]
const _: () = assert!(
    AWAKE.is_empty()
        || match BUILD {
            Some(version) =>
                matches!(u32::from_str_radix(version, 10), Ok(n) if n >= FIRST_WITH_AWAKE),
            None => false,
        },
    "AWAKE names fixes but the lock names no closed file that holds them: its version must be FIRST_WITH_AWAKE or a later number"
);

/// The list `closed_run` is handed: the ids of its fixes, comma-separated.
pub fn awake() -> String {
    [AWAKE, TEST_AWAKE].concat().join(",")
}

/// The room of a build id with its zero.
pub const BUILD_CAP: usize = 33;

/// What hr_core hands `closed_run`. `abi` stays first: a closed part of another version reads only that.
#[repr(C)]
pub struct Call {
    pub abi: u32,
    /// The launch block: the closed part appends its fixes' lines to the report.
    pub block: *mut LaunchBlock,
    /// [`awake`], zero-terminated.
    pub awake: *const u8,
    /// The build hr_core expects ([`BUILD`]); the closed part answers with its own. Zero-terminated.
    pub build: [u8; BUILD_CAP],
}

/// `closed_run`, the one export of `hr_closed.dll`: returns its [`ABI`], and has run its fixes only when that and the build are the ones asked for.
pub type ClosedRun = unsafe extern "C" fn(call: *mut Call) -> u32;

/// One fix of the closed part: its id in the report and how it is applied.
pub type Fix<G> = (&'static str, fn(&mut G) -> Outcome);

/// The closed part's run: applies, in the list's order, each of `fixes` that `awake` (comma-separated ids) names, but one already reported (by hr_core, or earlier
/// in the list). One the player's setting leaves out (`skip`) is reported so.
pub fn apply<G>(
    game: &mut G,
    fixes: &[Fix<G>],
    awake: &str,
    skip: &str,
    reported: impl Fn(&str) -> bool,
    mut report: impl FnMut(&str, Line),
) {
    let listed = |list: &str, id| list.split(',').any(|l| l == id);
    for &(id, fix) in fixes {
        if !listed(awake, id) || reported(id) {
            continue;
        }
        if listed(skip, id) {
            report(id, Line::Skipped);
            continue;
        }
        match fix(game) {
            Ok(()) => report(id, Line::Applied),
            Err(why) => report(id, Line::NotApplied(&why)),
        }
    }
}

#[cfg(all(windows, target_arch = "x86"))]
pub use process::{load, serve};

/// Both sides inside the game.
#[cfg(all(windows, target_arch = "x86"))]
mod process {
    use super::{ABI, BUILD_CAP, Call, ClosedRun, Fix};
    use crate::block::{self, LaunchBlock};
    use crate::inproc::InProcGame;
    use std::ffi::{CStr, CString};
    use windows_sys::Win32::Foundation::GetLastError;
    use windows_sys::Win32::System::Diagnostics::Debug::{
        SEM_FAILCRITICALERRORS, SEM_NOGPFAULTERRORBOX, SEM_NOOPENFILEERRORBOX, SetThreadErrorMode,
    };
    use windows_sys::Win32::System::LibraryLoader::{
        GetProcAddress, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR, LOAD_LIBRARY_SEARCH_SYSTEM32,
        LoadLibraryExW,
    };

    /// Loads the closed part at `path` (a full path, zero-terminated) and runs it with the awake fixes `awake`; why it did not run, expected to be build `build`.
    /// Never unloaded: its fixes may point the game's calls into it. No Windows box for a damaged or blocked file, and none for a crash inside it.
    ///
    /// # Safety
    /// `block` is this process's launch block, and no other thread writes its report meanwhile.
    pub unsafe fn load(
        path: &[u16],
        block: *mut LaunchBlock,
        awake: &str,
        build: &str,
    ) -> Result<(), String> {
        assert_eq!(path.last(), Some(&0), "the path ends in a zero");
        let mut before = 0;
        // SAFETY: the thread's own error mode, put back below; the caller's contract for the rest.
        unsafe {
            SetThreadErrorMode(
                SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX,
                &mut before,
            );
            let outcome = load_and_call(path, block, awake, build);
            SetThreadErrorMode(before, core::ptr::null_mut());
            outcome
        }
    }

    unsafe fn load_and_call(
        path: &[u16],
        block: *mut LaunchBlock,
        awake: &str,
        build: &str,
    ) -> Result<(), String> {
        let awake = CString::new(awake).map_err(|_| "a bad list of fixes")?;
        let mut call = Call {
            abi: ABI,
            block,
            awake: awake.as_ptr().cast(),
            build: c_text(build),
        };
        // SAFETY: a zero-terminated full path; what the DLL needs is looked for beside it and in Windows' folder only. The export has the agreed signature.
        let theirs = unsafe {
            let module = LoadLibraryExW(
                path.as_ptr(),
                core::ptr::null_mut(),
                LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32,
            );
            if module.is_null() {
                return Err(format!("Windows error {}", GetLastError()));
            }
            let export = GetProcAddress(module, c"closed_run".as_ptr().cast())
                .ok_or("it has no closed_run")?;
            let closed_run: ClosedRun = core::mem::transmute(export);
            closed_run(&mut call)
        };
        if theirs != ABI {
            return Err(format!("it has interface version {theirs}, not {ABI}"));
        }
        let answered = text(&call.build);
        if answered != build.as_bytes() {
            return Err(format!(
                "it is build {}, not {build}",
                String::from_utf8_lossy(answered)
            ));
        }
        Ok(())
    }

    /// `closed_run` of a closed part built on this crate, whose build is `own` and whose fixes are `fixes`.
    ///
    /// # Safety
    /// `call` is what [`load`] hands: its block is this process's launch block, its `awake` a zero-terminated text.
    pub unsafe fn serve(own: &str, fixes: &[Fix<InProcGame>], call: *mut Call) -> u32 {
        // SAFETY: the caller's; `abi` is the first field in every version.
        unsafe {
            if (&raw const (*call).abi).read() != ABI {
                return ABI;
            }
            let call = &mut *call;
            let asked = text(&call.build) == own.as_bytes();
            call.build = c_text(own);
            if !asked {
                return ABI;
            }
            let awake = CStr::from_ptr(call.awake.cast()).to_string_lossy();
            let block = call.block;
            let snap = block.read_volatile();
            let mut game = InProcGame::new(snap.entry, &snap.entry_bytes[..5]);
            super::apply(
                &mut game,
                fixes,
                &awake,
                &snap.skip_list(),
                |id| block::reported(block, id),
                |id, line| block::append(block, id, line),
            );
        }
        ABI
    }

    /// `text` with its zero, cut to fit.
    fn c_text(text: &str) -> [u8; BUILD_CAP] {
        let mut out = [0; BUILD_CAP];
        let n = text.len().min(BUILD_CAP - 1);
        out[..n].copy_from_slice(&text.as_bytes()[..n]);
        out
    }

    /// Up to the first zero.
    fn text(bytes: &[u8; BUILD_CAP]) -> &[u8] {
        bytes.split(|&b| b == 0).next().unwrap_or_default()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    type Log = Vec<&'static str>;

    fn run(game: &mut Log, awake: &str, skip: &str, already: &[&str]) -> Vec<(String, String)> {
        let fixes: &[Fix<Log>] = &[
            ("one", |g| {
                g.push("one");
                Ok(())
            }),
            ("two", |g| {
                g.push("two");
                Err("other bytes".into())
            }),
        ];
        let mut lines = Vec::new();
        apply(
            game,
            fixes,
            awake,
            skip,
            |id| already.contains(&id),
            |id, line| lines.push((id.to_string(), crate::block::line(id, line))),
        );
        lines
    }

    #[test]
    fn only_the_awake_fixes_run_and_one_already_reported_or_left_out_does_not() {
        let mut game = Vec::new();
        assert_eq!(run(&mut game, "", "", &[]), []);
        assert!(game.is_empty(), "nothing awake: the game is not touched");

        let lines = run(&mut game, "two,one", "", &[]);
        assert_eq!(game, ["one", "two"], "the list's own order");
        assert_eq!(lines[0].1, "one\ta\t\n");
        assert_eq!(lines[1].1, "two\tn\tother bytes\n");

        game.clear();
        let lines = run(&mut game, "one,two", "two", &["one"]);
        assert!(game.is_empty(), "reported or left out: not applied");
        assert_eq!(
            lines,
            [("two".into(), "two\ts\t\n".into())],
            "a fix hr_core reported gets no second line"
        );
    }
}
