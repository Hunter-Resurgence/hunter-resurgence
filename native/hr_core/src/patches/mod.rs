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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::{Outcome, d, expect};

    type Range = (u32, u32);

    /// One fix's footprint in the image: the places it checks (their bytes) and the places it writes, as offsets from the image base.
    struct Fix {
        name: &'static str,
        checks: Vec<(u32, Vec<u8>)>,
        apply: fn(&mut FakeGame) -> Outcome,
        /// Places of a fix with no table of checks, read and written alike: they count on both sides.
        places: Vec<Range>,
    }

    fn fix(name: &'static str, checks: &[(u32, &str)], apply: fn(&mut FakeGame) -> Outcome) -> Fix {
        Fix {
            name,
            checks: checks
                .iter()
                .map(|(at, hex)| (*at, expect(hex, IMAGE)))
                .collect(),
            apply,
            places: Vec::new(),
        }
    }

    fn range(at: u32, len: usize) -> Range {
        (at, at + len as u32)
    }

    fn overlap(a: Range, b: Range) -> bool {
        a.0 < b.1 && b.0 < a.1
    }

    /// Every fix of the launcher with a table of checks (a fix moved or renamed would otherwise drop out silently, so the count is asserted), then the places of those without one.
    fn fixes() -> Vec<Fix> {
        macro_rules! with_checks {
            ($($m:ident::$t:ident),* $(,)?) => {
                vec![$(fix(stringify!($m), $m::$t::KNOWN.checks, |g| $m::$t::KNOWN.apply(g))),*]
            };
        }
        let mut fixes = with_checks!(
            coat_table::CoatTable,
            confirm_score::ConfirmScore,
            dog_answer::DogAnswer,
            empty_fetch::EmptyFetch,
            frameless_start::FramelessStart,
            help_hint::HelpHint,
            joint_guard::JointGuard,
            lodge_far::LodgeFar,
            lodge_flag::LodgeFlag,
            lodge_join::LodgeJoin,
            lodge_recount::LodgeRecount,
            lodge_visibility::LodgeVisibility,
            pellet_organs::PelletOrgans,
            predator_self::PredatorSelf,
            rabbit_sound::RabbitSound,
            rack_draw::RackDraw,
            remote_kill::RemoteKill,
            shot_scale::ShotScale,
            shot_weapon_name::ShotWeaponName,
            spawn_fuel::SpawnFuel,
        );
        assert_eq!(fixes.len(), 20);
        // the lodge recount also checks the import of `GetTickCount` and its name
        let recount = lodge_recount::LodgeRecount::KNOWN;
        let at = fixes
            .iter()
            .position(|f| f.name == "lodge_recount")
            .unwrap();
        fixes[at]
            .checks
            .push((recount.tick, d(recount.tick_name).to_vec()));
        fixes[at]
            .checks
            .push((recount.tick_name + 2, b"GetTickCount\0".to_vec()));

        let mut without = |name, places: Vec<Range>| {
            fixes.push(Fix {
                name,
                checks: Vec::new(),
                apply: |_| Ok(()),
                places,
            })
        };
        let goose = goose_call::GooseCall::KNOWN;
        without(
            "goose_call",
            vec![
                range(goose.site, 5),
                range(goose.args, 13),
                range(goose.category_push, 7),
                range(goose.category, 22),
                range(goose.register, 12),
            ],
        );
        without(
            "crash_redirect",
            vec![range(crash_redirect::CrashRedirect::KNOWN.site - 10, 16)],
        );
        without(
            "decompression",
            vec![range(decompression::Decompression::KNOWN.site - 15, 20)],
        );
        without("log_lock", vec![range(log_lock::LogLock::KNOWN.table, 12)]);
        without(
            "key_bindings",
            key_bindings::KeyBindings::KNOWN
                .templates
                .iter()
                .map(|(at, _, tail)| range(*at, 43 + tail.len() / 2 + 1))
                .collect(),
        );
        let host = host_patch::HostPatch::KNOWN;
        without(
            "host_patch",
            host.loads
                .iter()
                .map(|(at, _)| range(*at, 5))
                .chain(host.pushes.iter().map(|at| range(*at, 2)))
                .collect(),
        );
        fixes
    }

    /// No fix writes in a place another fix checks or writes; every ordered pair is compared, so both directions are covered.
    /// Each fix's writes come from applying it to an image made of its own checks.
    #[test]
    fn no_fix_writes_where_another_checks_or_writes() {
        let mut footprints = Vec::new();
        for f in fixes() {
            let mut memory = vec![0u8; 12_000_000];
            for (at, bytes) in &f.checks {
                memory[*at as usize..][..bytes.len()].copy_from_slice(bytes);
            }
            let size = memory.len() as u32;
            let mut game = FakeGame::new(IMAGE, memory);
            assert_eq!(
                (f.apply)(&mut game),
                Ok(()),
                "{} does not apply on an image of its own checks",
                f.name
            );
            let writes: Vec<Range> = game
                .writes
                .iter()
                .filter(|(at, _)| *at >= IMAGE && *at - IMAGE < size)
                .map(|(at, bytes)| range(*at - IMAGE, bytes.len()))
                .chain(f.places.iter().copied())
                .collect();
            assert!(
                f.checks.is_empty() || !writes.is_empty(),
                "{} wrote nothing in the image",
                f.name
            );
            let checks: Vec<Range> = f
                .checks
                .iter()
                .map(|(at, bytes)| range(*at, bytes.len()))
                .chain(f.places.iter().copied())
                .collect();
            footprints.push((f.name, checks, writes));
        }
        for (a, _, writes) in &footprints {
            for (b, checks, other_writes) in &footprints {
                if a == b {
                    continue;
                }
                for w in writes {
                    for c in checks {
                        assert!(!overlap(*w, *c), "{a} writes {w:?} where {b} checks {c:?}");
                    }
                    for c in other_writes {
                        assert!(!overlap(*w, *c), "{a} writes {w:?} where {b} writes {c:?}");
                    }
                }
            }
        }
    }
}
