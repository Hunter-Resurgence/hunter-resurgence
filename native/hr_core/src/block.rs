//! The launch block: what the launcher writes into the suspended game for `init`, and where `init` answers. The launcher (`src/Launcher/HrCore.cs`) writes the same offsets.
//! Little-endian, no pointers wider than 32 bits, so the layout is the same in the 32-bit game and in a 64-bit test.

use core::mem::offset_of;
use core::sync::atomic::{Ordering, fence};

pub const MAGIC: u32 = u32::from_le_bytes(*b"HRLB");
pub const ABI: u32 = 1;

/// `status`, written by the stub and `init`; the launcher waits for anything but `PENDING` and `RUNNING`.
pub mod status {
    /// Written by the launcher.
    pub const PENDING: u32 = 0;
    /// `init` runs.
    pub const RUNNING: u32 = 1;
    /// The fixes are applied (each as it could) and the payload ran or was skipped: the report is complete, `init` waits for `go`.
    pub const DONE: u32 = 2;
    /// The host patch refused: nothing after it was applied; the launcher ends the game.
    pub const REFUSED: u32 = 3;
    /// Written by the stub: `hr_core.dll` or its `init` could not be loaded; the launcher ends the game.
    pub const LOAD_FAILED: u32 = 4;
    /// The payload found the game's memory changed under it: the launcher ends the game with a neutral text.
    pub const TAMPERED: u32 = 5;
    /// The closed part is running: written before `hr_closed.dll` is loaded. `init` waits for `go::CLOSED_SEEN`, so a game that ends or stops answering in this
    /// status did so in the closed part, and the launcher knows it however fast that was.
    pub const CLOSED: u32 = 6;
    /// The closed part returned (or could not be loaded): what follows is not its doing. `init` waits for `go::CLOSED_ENDED_SEEN`.
    pub const CLOSED_ENDED: u32 = 7;
}

/// `go`, written by the launcher once it has read the report.
pub mod go {
    pub const WAIT: u32 = 0;
    /// Restore the entry and let the game run.
    pub const RUN: u32 = 1;
    /// The launcher has seen `status::CLOSED`.
    pub const CLOSED_SEEN: u32 = 2;
    /// The launcher has seen `status::CLOSED_ENDED`.
    pub const CLOSED_ENDED_SEEN: u32 = 3;
}

/// `flags`: the start's choices, as `GameProcess.Patch` took them.
pub mod flags {
    /// A direct start: the host patch with `canonical` and `host`, the key binding patch, the decompression patch (with `COMPRESSION`), the crash reporter's redirect (with `REPORTER_OFF`).
    pub const DIRECT: u32 = 1;
    /// A Borderless start: the frameless start patch.
    pub const FRAMELESS: u32 = 2;
    /// The server's switch of the decompression patch.
    pub const COMPRESSION: u32 = 4;
    /// The start's arguments turn the crash reporter off.
    pub const REPORTER_OFF: u32 = 8;
    /// The crash reporter's two DLLs are the clean files.
    pub const DLLS_CLEAN: u32 = 16;
    /// The launcher's staging profile: its content folder is `hunter-resurgence-staging\content`, like its data folder.
    pub const STAGING: u32 = 32;
    /// No content folder is looked at (the launcher's tests run in a sandbox that must not read the Windows user's folders): the content folder fix reports off.
    pub const NO_CONTENT: u32 = 64;
    /// Leaves out the antler colour place of the reindeer's kin (`species_kin`): their antlers get the generic colours. The roe deer's colour places, which decide its colour score, and the moose's white antlers are always written. No launcher setting sets it.
    pub const NO_ANTLER_COLOUR: u32 = 128;
    /// The hunt starts in a seasonal event's evening hours: the end of day fix (`day_end`) moves the game's end of day past midnight.
    pub const NO_DAY_END: u32 = 256;
    /// `hr_closed.dll` is loaded: the launcher has checked the file. Without it none is.
    pub const CLOSED: u32 = 512;
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct LaunchBlock {
    pub magic: u32,
    pub abi: u32,
    pub status: u32,
    pub go: u32,
    pub flags: u32,
    /// The address of the exe's entry point, where the launcher wrote the jump to the stub.
    pub entry: u32,
    /// The entry's first bytes before the jump (5 used), which `init` puts back.
    pub entry_bytes: [u8; 8],
    /// The server's per-launch seed; zeros when it sent none.
    pub seed: [u8; 16],
    /// The address and the size of the payload blob in the game; 0 when there is none.
    pub payload: u32,
    pub payload_len: u32,
    /// Seconds since 1970 by the server's clock (the launcher's measure); 0: not known, the PC's clock is used.
    pub now: u64,
    pub launch_id_len: u8,
    pub launch_id: [u8; 63],
    /// The name the game has built in (`game_web_host`), ASCII.
    pub canonical_len: u8,
    pub canonical: [u8; 127],
    /// The name the server announced, ASCII.
    pub host_len: u8,
    pub host: [u8; 127],
    /// The report `init` writes: its address and capacity (the launcher's), and its length (`init`'s).
    pub report: u32,
    pub report_cap: u32,
    pub report_len: u32,
    /// The address of the ids of the fixes to leave out (the player's `skip_patches`), comma-separated ASCII ending in a zero; 0: none.
    pub skip: u32,
}

const _: () = {
    assert!(offset_of!(LaunchBlock, status) == 8);
    assert!(offset_of!(LaunchBlock, go) == 12);
    assert!(offset_of!(LaunchBlock, flags) == 16);
    assert!(offset_of!(LaunchBlock, entry) == 20);
    assert!(offset_of!(LaunchBlock, entry_bytes) == 24);
    assert!(offset_of!(LaunchBlock, seed) == 32);
    assert!(offset_of!(LaunchBlock, payload) == 48);
    assert!(offset_of!(LaunchBlock, payload_len) == 52);
    assert!(offset_of!(LaunchBlock, now) == 56);
    assert!(offset_of!(LaunchBlock, launch_id_len) == 64);
    assert!(offset_of!(LaunchBlock, canonical_len) == 128);
    assert!(offset_of!(LaunchBlock, host_len) == 256);
    assert!(offset_of!(LaunchBlock, report) == 384);
    assert!(offset_of!(LaunchBlock, report_cap) == 388);
    assert!(offset_of!(LaunchBlock, report_len) == 392);
    assert!(offset_of!(LaunchBlock, skip) == 396);
    assert!(size_of::<LaunchBlock>() == 400);
};

/// One line of the report: `id`, a tab, `a` (applied), `n` (not applied), `o` (off) or `s` (skipped by the player's setting), a tab, the reason (empty but for `n`), a newline.
/// The launcher turns each into the line `launcher.log` had before (`src/Launcher/HrCore.cs`). Ids: the ones `crate::patches::apply_all` reports, and `payload`.
pub fn line(id: &str, outcome: Line) -> String {
    match outcome {
        Line::Applied => format!("{id}\ta\t\n"),
        Line::NotApplied(why) => format!("{id}\tn\t{}\n", why.replace(['\t', '\n', '\r'], " ")),
        Line::Off => format!("{id}\to\t\n"),
        Line::Skipped => format!("{id}\ts\t\n"),
    }
}

pub enum Line<'a> {
    Applied,
    NotApplied(&'a str),
    Off,
    Skipped,
}

/// Appends the line to the launcher's report buffer; a line that does not fit whole is dropped.
///
/// # Safety
/// `block` is this process's launch block, its `report` is 0 or `report_cap` writable bytes, and no other thread writes the report meanwhile.
pub unsafe fn append(block: *mut LaunchBlock, id: &str, outcome: Line) {
    let line = line(id, outcome);
    // SAFETY: see above; the launcher reads from its own process, so each field is read and written on its own, volatile.
    unsafe {
        let buffer = (&raw const (*block).report).read_volatile();
        let cap = (&raw const (*block).report_cap).read_volatile();
        let len = (&raw const (*block).report_len).read_volatile();
        let Some(end) = u32::try_from(line.len())
            .ok()
            .and_then(|n| len.checked_add(n))
        else {
            return;
        };
        if buffer == 0 || end > cap {
            return;
        }
        core::ptr::copy_nonoverlapping(
            line.as_ptr(),
            (buffer as usize + len as usize) as *mut u8,
            line.len(),
        );
        fence(Ordering::Release);
        (&raw mut (*block).report_len).write_volatile(end);
    }
}

/// Whether the report already has a line for `id`.
///
/// # Safety
/// As for [`append`].
pub unsafe fn reported(block: *const LaunchBlock, id: &str) -> bool {
    // SAFETY: see above.
    unsafe {
        let buffer = (&raw const (*block).report).read_volatile();
        if buffer == 0 {
            return false;
        }
        let len = (&raw const (*block).report_len).read_volatile();
        core::slice::from_raw_parts(buffer as usize as *const u8, len as usize)
            .split(|&b| b == b'\n')
            .any(|l| l.split(|&b| b == b'\t').next() == Some(id.as_bytes()))
    }
}

impl LaunchBlock {
    /// The ids of the fixes the player's setting leaves out, comma-separated.
    ///
    /// # Safety
    /// `skip` is 0 or the address of a zero-terminated text in this process.
    pub unsafe fn skip_list(&self) -> String {
        match self.skip {
            0 => String::new(),
            // SAFETY: see above; the launcher wrote it in the page of the block, before the game ran.
            at => unsafe { core::ffi::CStr::from_ptr(at as usize as *const core::ffi::c_char) }
                .to_string_lossy()
                .into_owned(),
        }
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn the_launch_flags_are_distinct_powers_of_two() {
        use super::flags::*;
        let all = [
            DIRECT,
            FRAMELESS,
            COMPRESSION,
            REPORTER_OFF,
            DLLS_CLEAN,
            STAGING,
            NO_CONTENT,
            NO_ANTLER_COLOUR,
            NO_DAY_END,
            CLOSED,
        ];
        assert!(all.iter().all(|f| f.is_power_of_two()));
        assert_eq!(all.iter().fold(0, |a, f| a | f), all.iter().sum::<u32>());
    }
}
