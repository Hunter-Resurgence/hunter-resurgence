//! The fixes, one module each, applied in the order `GameProcess.Patch` used.
//!
//! Each module holds one record type with public fields (so a test can place it on a synthetic image), a `KNOWN` constant for the supported exe, and
//! `fn apply(&self, game: &mut impl Game, ..) -> Outcome`: `Ok(())` when applied, else the reason, and nothing written unless every check passed.

use crate::block::Line;
use crate::game::Game;

pub mod antler_location;
pub mod coat_table;
pub mod confirm_score;
pub mod content_folder;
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
pub mod species_kin;
pub mod species_slots;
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
    /// The content folder, from the player's local application data (`content_folder::resolve`).
    pub content: content_folder::Folder,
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
    match &start.content {
        Ok(Some(folder)) => tell(
            report,
            "content_folder",
            content_folder::ContentFolder::KNOWN.apply(game, folder),
        ),
        Ok(None) => report("content_folder", Line::Off),
        Err(why) => report("content_folder", Line::NotApplied(why)),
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
    }

    fn fix(name: &'static str, checks: &[(u32, &str)], apply: fn(&mut FakeGame) -> Outcome) -> Fix {
        Fix {
            name,
            checks: checks
                .iter()
                .map(|(at, hex)| (*at, expect(hex, IMAGE)))
                .collect(),
            apply,
        }
    }

    fn range(at: u32, len: usize) -> Range {
        (at, at + len as u32)
    }

    fn overlap(a: Range, b: Range) -> bool {
        a.0 < b.1 && b.0 < a.1
    }

    /// Every fix of the launcher with a table of checks (a fix moved or renamed would otherwise drop out silently, so the count is asserted).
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
        fixes.push(fix(
            "content_folder",
            content_folder::ContentFolder::KNOWN.checks,
            |g| content_folder::ContentFolder::KNOWN.apply(g, b"C:\\content"),
        ));
        // the species fixes read more than their table of checks (the name tables and the names), which `places` gives
        fixes.push(Fix {
            name: "species_slots",
            checks: species_slots::places(&species_slots::SpeciesSlots::KNOWN, IMAGE),
            apply: |g| species_slots::SpeciesSlots::KNOWN.apply(g),
        });
        fixes.push(Fix {
            name: "species_kin",
            checks: species_kin::SpeciesKin::KNOWN
                .sites
                .iter()
                .map(|s| (s.at, expect(s.expect, IMAGE)))
                .collect(),
            apply: |g| species_kin::SpeciesKin::KNOWN.apply(g, true),
        });
        fixes.push(fix(
            "antler_location",
            antler_location::AntlerLocation::KNOWN.checks,
            |g| antler_location::AntlerLocation::KNOWN.apply(g),
        ));
        assert_eq!(fixes.len(), 24);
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

        fixes
    }

    /// The fixes with no table of checks: what each reads and writes in the image when it applies on its own recorded `applied at 4194304` image, so no place is listed by hand.
    /// The two scans of a whole section (the key bindings' data, the host patch's code) are left out: they read far more than the fix checks.
    const WITHOUT_TABLE: [&str; 6] = [
        "goose_call",
        "crash_redirect",
        "decompression",
        "log_lock",
        "key_bindings",
        "host_patch",
    ];

    type Footprint = (&'static str, Vec<Range>, Vec<Range>);

    /// The ranges in the image, as offsets, of the reads and the writes of an applied game: reads then writes.
    fn footprint(name: &'static str, game: &FakeGame, scans: &[(u32, u32)]) -> Footprint {
        let size = game.memory.len() as u32;
        let inside = |at: u32| at >= IMAGE && at - IMAGE < size;
        let checks = game
            .reads
            .iter()
            .filter(|(at, count)| inside(*at) && !scans.contains(&(*at - IMAGE, *count as u32)))
            .map(|(at, count)| range(*at - IMAGE, *count))
            .collect();
        let writes = game
            .writes
            .iter()
            .filter(|(at, _)| inside(*at))
            .map(|(at, bytes)| range(*at - IMAGE, bytes.len()))
            .collect();
        (name, checks, writes)
    }

    /// The footprints of the fixes with no table of checks (the same on both sides of every pair, so both directions are covered).
    fn footprints_without_table() -> Vec<Footprint> {
        let keys = key_bindings::KeyBindings::KNOWN;
        let host = host_patch::HostPatch::KNOWN;
        let scans = [(keys.data, keys.data_size), (host.code, host.code_size)];
        WITHOUT_TABLE
            .iter()
            .map(|name| footprint(name, &vectors::applied(name), &scans))
            .collect()
    }

    /// No fix writes in a place another fix checks or writes; every ordered pair is compared, so both directions are covered.
    /// Each fix's writes come from applying it to an image made of its own checks (the fixes with a table), or to its recorded image (the others).
    #[test]
    fn no_fix_writes_where_another_checks_or_writes() {
        let mut footprints = footprints_without_table();
        for f in fixes() {
            let mut memory = vec![0u8; species_slots::IMAGE_SIZE];
            for (at, bytes) in &f.checks {
                memory[*at as usize..][..bytes.len()].copy_from_slice(bytes);
            }
            let mut game = FakeGame::new(IMAGE, memory);
            assert_eq!(
                (f.apply)(&mut game),
                Ok(()),
                "{} does not apply on an image of its own checks",
                f.name
            );
            let (_, _, writes) = footprint(f.name, &game, &[]);
            assert!(!writes.is_empty(), "{} wrote nothing in the image", f.name);
            let checks = f
                .checks
                .iter()
                .map(|(at, bytes)| range(*at, bytes.len()))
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
