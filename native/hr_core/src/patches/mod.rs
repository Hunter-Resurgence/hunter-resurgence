//! The fixes, one module each, applied in the order `GameProcess.Patch` used.
//!
//! Each module holds one record type with public fields (so a test can place it on a synthetic image), a `KNOWN` constant for the supported exe, and
//! `fn apply(&self, game: &mut impl Game, ..) -> Outcome`: `Ok(())` when applied, else the reason, and nothing written unless every check passed.

use crate::block::Line;
use crate::game::Game;

pub mod coat_table;
pub mod confirm_score;
pub mod crash_redirect;
pub mod decompression;
pub mod dog_answer;
pub mod empty_fetch;
pub mod frameless_start;
pub mod goose_call;
pub mod help_hint;
pub mod host_patch;
pub mod joint_guard;
pub mod key_bindings;
pub mod lodge_far;
pub mod lodge_flag;
pub mod lodge_join;
pub mod lodge_recount;
pub mod lodge_visibility;
pub mod log_lock;
pub mod pellet_organs;
pub mod predator_self;
pub mod rabbit_sound;
pub mod rack_draw;
pub mod remote_kill;
pub mod shot_scale;
pub mod shot_weapon_name;
pub mod spawn_fuel;

/// What a start asks for, from the launch block's flags.
pub struct Start<'a> {
    /// A direct start: the name the game has built in and the one the server announced.
    pub direct: Option<Direct<'a>>,
    pub frameless: bool,
    pub compression: bool,
    pub reporter_off: bool,
    pub dlls_clean: bool,
}

pub struct Direct<'a> {
    pub canonical: &'a str,
    pub host: &'a str,
}

/// Applies every fix the start asks for, in order, telling `report` each outcome by its id. False when the host patch refused: nothing after it was applied, and the launcher ends the game.
pub fn apply_all(game: &mut impl Game, start: &Start, report: &mut dyn FnMut(&'static str, Line)) -> bool {
    let _ = (game, start, report);
    todo!("ported from GameProcess.Patch")
}
