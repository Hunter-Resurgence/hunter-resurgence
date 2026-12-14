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
#[cfg(test)]
mod vectors;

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
/// Only the host patch's refusal stops the start; every other fix that does not apply is reported and the game starts without it.
pub fn apply_all(
    game: &mut impl Game,
    start: &Start,
    report: &mut dyn FnMut(&'static str, Line),
) -> bool {
    fn tell(
        report: &mut dyn FnMut(&'static str, Line),
        id: &'static str,
        outcome: crate::game::Outcome,
    ) {
        match outcome {
            Ok(()) => report(id, Line::Applied),
            Err(why) => report(id, Line::NotApplied(&why)),
        }
    }
    if let Some(d) = &start.direct {
        let host = host_patch::HostPatch::KNOWN.apply(game, d.canonical, d.host);
        let refused = host.is_err();
        tell(report, "host_patch", host);
        if refused {
            return false;
        }
    }
    tell(
        report,
        "goose_call",
        goose_call::GooseCall::KNOWN.apply(game),
    );
    tell(
        report,
        "rabbit_sound",
        rabbit_sound::RabbitSound::KNOWN.apply(game),
    );
    tell(
        report,
        "coat_table",
        coat_table::CoatTable::KNOWN.apply(game),
    );
    tell(
        report,
        "dog_answer",
        dog_answer::DogAnswer::KNOWN.apply(game),
    );
    tell(
        report,
        "joint_guard",
        joint_guard::JointGuard::KNOWN.apply(game),
    );
    tell(
        report,
        "empty_fetch",
        empty_fetch::EmptyFetch::KNOWN.apply(game),
    );
    tell(
        report,
        "shot_weapon_name",
        shot_weapon_name::ShotWeaponName::KNOWN.apply(game),
    );
    tell(report, "help_hint", help_hint::HelpHint::KNOWN.apply(game));
    tell(
        report,
        "confirm_score",
        confirm_score::ConfirmScore::KNOWN.apply(game),
    );
    tell(
        report,
        "predator_self",
        predator_self::PredatorSelf::KNOWN.apply(game),
    );
    tell(report, "rack_draw", rack_draw::RackDraw::KNOWN.apply(game));
    tell(
        report,
        "pellet_organs",
        pellet_organs::PelletOrgans::KNOWN.apply(game),
    );
    tell(
        report,
        "lodge_join",
        lodge_join::LodgeJoin::KNOWN.apply(game),
    );
    tell(
        report,
        "lodge_flag",
        lodge_flag::LodgeFlag::KNOWN.apply(game),
    );
    tell(report, "lodge_far", lodge_far::LodgeFar::KNOWN.apply(game));
    tell(
        report,
        "lodge_visibility",
        lodge_visibility::LodgeVisibility::KNOWN.apply(game),
    );
    tell(
        report,
        "lodge_recount",
        lodge_recount::LodgeRecount::KNOWN.apply(game),
    );
    tell(
        report,
        "remote_kill",
        remote_kill::RemoteKill::KNOWN.apply(game),
    );
    tell(
        report,
        "spawn_fuel",
        spawn_fuel::SpawnFuel::KNOWN.apply(game),
    );
    tell(
        report,
        "shot_scale",
        shot_scale::ShotScale::KNOWN.apply(game),
    );
    if start.frameless {
        tell(
            report,
            "frameless_start",
            frameless_start::FramelessStart::KNOWN.apply(game),
        );
    }
    if let Some(d) = &start.direct {
        tell(
            report,
            "key_bindings",
            key_bindings::KeyBindings::KNOWN.apply(game),
        );
        if start.compression {
            tell(
                report,
                "decompression",
                decompression::Decompression::KNOWN.apply(game),
            );
        } else {
            report("decompression", Line::Off);
        }
        if start.reporter_off {
            tell(
                report,
                "crash_redirect",
                crash_redirect::CrashRedirect::KNOWN.apply(game, d.host, start.dlls_clean),
            );
        }
    }
    tell(report, "log_lock", log_lock::LogLock::KNOWN.apply(game));
    true
}
