//! The heartbeat tag: a few bytes the game's heartbeat may carry to show the server it runs with the signed payload.
//!
//! `hr_core` makes no tag itself: only a payload can register a tagger (`PayloadContext::set_tagger`). Without a payload nothing ever registers one,
//! so `hr_tag` answers 0 (no tag) for the whole run, and the server must treat a missing tag as the normal case of a build without a payload key.

use core::sync::atomic::{AtomicUsize, Ordering};

/// The version of `PayloadContext` a payload is handed.
pub const ABI: u32 = 1;

/// What a payload's entry receives, valid for that call only. The game is 32-bit: four 4-byte fields, 16 bytes, no padding.
#[repr(C)]
pub struct PayloadContext {
    /// `ABI`.
    pub abi: u32,
    /// The address of the launch block (`crate::block::LaunchBlock`).
    pub block: u32,
    /// Where the exe is loaded.
    pub image: u32,
    /// Registers the payload's tagger (a `Tagger`, by address); 0 removes it.
    pub set_tagger: extern "system" fn(usize),
}

#[cfg(target_pointer_width = "32")]
const _: () = {
    assert!(core::mem::offset_of!(PayloadContext, abi) == 0);
    assert!(core::mem::offset_of!(PayloadContext, block) == 4);
    assert!(core::mem::offset_of!(PayloadContext, image) == 8);
    assert!(core::mem::offset_of!(PayloadContext, set_tagger) == 12);
    assert!(size_of::<PayloadContext>() == 16);
};

/// Writes the tag of heartbeat `number`, whose body hashes to the 32 bytes at `body_sha256`, into `out` (room for `cap` bytes); returns its length, 0 for no tag.
pub type Tagger =
    extern "system" fn(number: u32, body_sha256: *const u8, out: *mut u8, cap: u32) -> u32;

static TAGGER: AtomicUsize = AtomicUsize::new(0);

extern "system" fn set_tagger(tagger: usize) {
    TAGGER.store(tagger, Ordering::Release);
}

pub fn context(block: u32, image: u32) -> PayloadContext {
    PayloadContext {
        abi: ABI,
        block,
        image,
        set_tagger,
    }
}

/// The tag of heartbeat `number` (see `Tagger`), or 0 when no payload registered a tagger.
#[cfg_attr(feature = "exports", unsafe(no_mangle))]
pub extern "C" fn hr_tag(number: u32, body_sha256: *const u8, out: *mut u8, cap: u32) -> u32 {
    match TAGGER.load(Ordering::Acquire) {
        0 => 0,
        f => {
            // SAFETY: only `set_tagger` stores here, and the payload hands it the address of a `Tagger`.
            let tagger = unsafe { core::mem::transmute::<usize, Tagger>(f) };
            tagger(number, body_sha256, out, cap)
        }
    }
}
