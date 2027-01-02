//! The fixes, one module each, applied in the order `GameProcess.Patch` used.
//!
//! Each module holds one record type with public fields (so a test can place it on a synthetic image), a `KNOWN` constant for the supported exe, and
//! `fn apply(&self, game: &mut impl Game, ..) -> Outcome`: `Ok(())` when applied, else the reason, and nothing written unless every check passed.

use crate::block::Line;
use crate::closed;
use crate::game::Game;

pub mod animation_list;
pub mod arrow_bone;
pub mod blind_seat;
pub mod body_remove;
pub mod box_announce;
pub mod caller_sender;
pub mod content_folder;
pub mod crash_redirect;
pub mod day_end;
pub mod decompression;
pub mod device_lost;
pub mod dog_bird;
pub mod empty_ammo;
pub mod empty_fetch;
pub mod file_buffering;
pub mod flock_landing;
pub mod goose_call;
pub mod host_answer;
pub mod host_patch;
pub mod item_position;
pub mod joint_guard;
pub mod key_bindings;
pub mod late_pong;
pub mod lodge_far;
pub mod lodge_floor;
pub mod log_lock;
pub mod lost_page;
pub mod migration_spot;
pub mod mission_call;
pub mod remote_kill;
pub mod shot_weapon_name;
pub mod stand_pickup;
pub mod stuck_death;
pub mod sunken_animals;
pub mod track_fade;
pub mod trophy_drag;
#[cfg(test)]
mod vectors;
pub mod wide_view;

/// What a start asks for, from the launch block's flags.
pub struct Start<'a> {
    /// A direct start: the name the game has built in and the one the server announced.
    pub direct: Option<Direct<'a>>,
    pub compression: bool,
    pub reporter_off: bool,
    pub dlls_clean: bool,
    /// The content folder, from the player's local application data (`content_folder::resolve`).
    pub content: content_folder::Folder,
    /// The hunt starts in the evening hours of a seasonal event: the game's end of day is moved past midnight (`day_end`).
    pub no_day_end: bool,
    /// The game or the content folder is on a drive whose sectors the game's reads do not fit (`file_buffering::needed`).
    pub buffered: bool,
    /// The ids of the fixes the player's support setting leaves out (`skip_patches`), comma-separated. The host patch is applied whatever this says.
    pub skip: &'a str,
}

impl Start<'_> {
    fn skips(&self, id: &str) -> bool {
        self.skip.split(',').any(|s| s == id)
    }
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
    // a fix the player leaves out is not even looked at; one that is the closed part's (`closed::AWAKE`) is left to it
    macro_rules! fix {
        ($id:literal, $outcome:expr $(,)?) => {
            if !closed::is_awake($id) {
                if start.skips($id) {
                    report($id, Line::Skipped)
                } else {
                    tell(report, $id, $outcome)
                }
            }
        };
    }
    if let Some(d) = &start.direct {
        let host = host_patch::HostPatch::KNOWN.apply(game, d.canonical, d.host);
        let refused = host.is_err();
        tell(report, "host_patch", host);
        if refused {
            return false;
        }
    }
    fix!("goose_call", goose_call::GooseCall::KNOWN.apply(game),);
    fix!("joint_guard", joint_guard::JointGuard::KNOWN.apply(game),);
    fix!("empty_fetch", empty_fetch::EmptyFetch::KNOWN.apply(game),);
    fix!("body_remove", body_remove::BodyRemove::KNOWN.apply(game),);
    fix!("dog_bird", dog_bird::DogBird::KNOWN.apply(game),);
    fix!(
        "shot_weapon_name",
        shot_weapon_name::ShotWeaponName::KNOWN.apply(game),
    );
    fix!("box_announce", box_announce::BoxAnnounce::KNOWN.apply(game),);
    fix!(
        "item_position",
        item_position::ItemPosition::KNOWN.apply(game),
    );
    fix!("lodge_far", lodge_far::LodgeFar::KNOWN.apply(game),);
    fix!("lodge_floor", lodge_floor::LodgeFloor::KNOWN.apply(game),);
    fix!("remote_kill", remote_kill::RemoteKill::KNOWN.apply(game),);
    fix!("stuck_death", stuck_death::StuckDeath::KNOWN.apply(game),);
    fix!(
        "migration_spot",
        migration_spot::MigrationSpot::KNOWN.apply(game),
    );
    if start.buffered || start.skips("file_buffering") {
        fix!(
            "file_buffering",
            file_buffering::FileBuffering::KNOWN.apply(game),
        );
    } else {
        report("file_buffering", Line::Off);
    }
    fix!(
        "animation_list",
        animation_list::AnimationList::KNOWN.apply(game),
    );
    fix!("track_fade", track_fade::TrackFade::KNOWN.apply(game),);
    fix!("trophy_drag", trophy_drag::TrophyDrag::KNOWN.apply(game),);
    fix!("arrow_bone", arrow_bone::ArrowBone::KNOWN.apply(game),);
    fix!("mission_call", mission_call::MissionCall::KNOWN.apply(game),);
    fix!("stand_pickup", stand_pickup::StandPickup::KNOWN.apply(game),);
    fix!(
        "sunken_animals",
        sunken_animals::SunkenAnimals::KNOWN.apply(game),
    );
    if start.no_day_end {
        fix!("day_end", day_end::DayEnd::KNOWN.apply(game));
    }
    if let Some(d) = &start.direct {
        fix!("key_bindings", key_bindings::KeyBindings::KNOWN.apply(game),);
        if start.compression {
            fix!(
                "decompression",
                decompression::Decompression::KNOWN.apply(game),
            );
        } else {
            report("decompression", Line::Off);
        }
        if start.reporter_off {
            fix!(
                "crash_redirect",
                crash_redirect::CrashRedirect::KNOWN.apply(game, d.host, start.dlls_clean),
            );
        }
    }
    // The fixes for the content folder's species and the folder itself are the closed part's. Where there is no folder to mount they have nothing to do, and that is said here, with or without that part.
    match &start.content {
        Ok(Some(_)) => {}
        other => {
            for id in ["species_slots", "species_kin", "antler_location"] {
                report(id, Line::Off);
            }
            match other {
                Err(why) => report("content_folder", Line::NotApplied(why)),
                _ => report("content_folder", Line::Off),
            }
            report("own_texts", Line::Off);
        }
    }
    fix!(
        "caller_sender",
        caller_sender::CallerSender::KNOWN.apply(game),
    );
    fix!("late_pong", late_pong::LatePong::KNOWN.apply(game),);
    fix!("lost_page", lost_page::LostPage::KNOWN.apply(game),);
    fix!("device_lost", device_lost::DeviceLost::KNOWN.apply(game),);
    fix!("wide_view", wide_view::WideView::KNOWN.apply(game),);
    fix!("host_answer", host_answer::HostAnswer::KNOWN.apply(game),);
    fix!(
        "flock_landing",
        flock_landing::FlockLanding::KNOWN.apply(game),
    );
    fix!("empty_ammo", empty_ammo::EmptyAmmo::KNOWN.apply(game),);
    fix!("blind_seat", blind_seat::BlindSeat::KNOWN.apply(game),);
    fix!("log_lock", log_lock::LogLock::KNOWN.apply(game),);
    true
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::{Outcome, expect};
    use std::collections::BTreeMap;

    type Range = (u32, u32);

    /// Past every checked place and the whole code section, which `remote_kill` reads.
    const IMAGE_SIZE: usize = 13_100_000;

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
        let fixes = with_checks!(
            animation_list::AnimationList,
            arrow_bone::ArrowBone,
            blind_seat::BlindSeat,
            body_remove::BodyRemove,
            box_announce::BoxAnnounce,
            caller_sender::CallerSender,
            day_end::DayEnd,
            device_lost::DeviceLost,
            dog_bird::DogBird,
            empty_ammo::EmptyAmmo,
            empty_fetch::EmptyFetch,
            flock_landing::FlockLanding,
            host_answer::HostAnswer,
            item_position::ItemPosition,
            joint_guard::JointGuard,
            late_pong::LatePong,
            lodge_far::LodgeFar,
            lodge_floor::LodgeFloor,
            lost_page::LostPage,
            migration_spot::MigrationSpot,
            mission_call::MissionCall,
            remote_kill::RemoteKill,
            file_buffering::FileBuffering,
            shot_weapon_name::ShotWeaponName,
            stand_pickup::StandPickup,
            stuck_death::StuckDeath,
            sunken_animals::SunkenAnimals,
            track_fade::TrackFade,
            trophy_drag::TrophyDrag,
            wide_view::WideView,
        );
        assert_eq!(fixes.len(), 30);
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

    /// The places the closed part's fixes ([`closed::AWAKE`]) read and write, as offsets from the image base (`tests_data/closed_places.json`). Their source is not here, so the list is what keeps a later fix off them.
    /// Left out is what one of them reads of another fix's writes on purpose: `screen_ratio` of `wide_view`'s call, `collectable_pick` of `track_pick`'s.
    fn closed_footprints() -> Vec<Footprint> {
        type Places<'a> = BTreeMap<&'a str, Vec<(u32, u32)>>;
        let list: BTreeMap<&str, Places> = serde_json::from_str(include_str!(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/tests_data/closed_places.json"
        )))
        .expect("the list is not valid");
        let mut ids = closed::AWAKE.to_vec();
        ids.sort_unstable();
        assert_eq!(
            ids,
            list.keys().copied().collect::<Vec<_>>(),
            "every awake fix, and no other, has its places listed"
        );
        closed::AWAKE
            .iter()
            .map(|&id| {
                let of = |key| {
                    list[id][key]
                        .iter()
                        .map(|&(at, len)| range(at, len as usize))
                        .collect()
                };
                (id, of("reads"), of("writes"))
            })
            .collect()
    }

    /// No fix writes in a place another fix checks or writes; every ordered pair is compared, so both directions are covered.
    /// Each fix's writes come from applying it to an image made of its own checks (the fixes with a table), or to its recorded image (the others); the closed part's are listed.
    #[test]
    fn no_fix_writes_where_another_checks_or_writes() {
        let mut footprints = footprints_without_table();
        footprints.extend(closed_footprints());
        for f in fixes() {
            let mut memory = vec![0u8; IMAGE_SIZE];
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
    #[test]
    fn the_content_folders_fixes_are_reported_here_only_where_there_is_no_folder_to_mount() {
        let cases = [
            (Ok(Some(b"C:\\content".to_vec())), None),
            (Ok(None), Some(('o', ""))),
            (
                Err("no short name".to_string()),
                Some(('n', "no short name")),
            ),
        ];
        for (content, folder) in cases {
            let mut game = FakeGame::new(IMAGE, vec![0; 8192]);
            let start = Start {
                direct: None,
                compression: true,
                reporter_off: false,
                dlls_clean: false,
                content,
                no_day_end: false,
                buffered: false,
                skip: "",
            };
            let mut lines = Vec::new();
            assert!(apply_all(&mut game, &start, &mut |id, line| {
                let (kind, why) = match line {
                    Line::NotApplied(why) => ('n', why.to_string()),
                    Line::Off => ('o', String::new()),
                    _ => ('a', String::new()),
                };
                if [
                    "species_slots",
                    "species_kin",
                    "antler_location",
                    "content_folder",
                    "own_texts",
                ]
                .contains(&id)
                {
                    lines.push((id, kind, why));
                }
            }));
            let expected = folder.map_or_else(Vec::new, |(kind, why)| {
                vec![
                    ("species_slots", 'o', String::new()),
                    ("species_kin", 'o', String::new()),
                    ("antler_location", 'o', String::new()),
                    ("content_folder", kind, why.to_string()),
                    ("own_texts", 'o', String::new()),
                ]
            });
            assert_eq!(expected, lines);
        }
    }

    #[test]
    fn the_end_of_day_moves_only_when_the_start_asks_for_it() {
        for asked in [false, true] {
            let mut memory = vec![0u8; IMAGE_SIZE];
            for (at, spec) in day_end::DayEnd::KNOWN.checks {
                let bytes = expect(spec, IMAGE);
                memory[*at as usize..][..bytes.len()].copy_from_slice(&bytes);
            }
            let mut game = FakeGame::new(IMAGE, memory);
            let start = Start {
                direct: None,
                compression: true,
                reporter_off: false,
                dlls_clean: false,
                content: Ok(None),
                no_day_end: asked,
                buffered: false,
                skip: "",
            };
            let mut lines = Vec::new();
            assert!(apply_all(&mut game, &start, &mut |id, line| {
                if id == "day_end" {
                    lines.push(matches!(line, Line::Applied));
                }
            }));
            // not asked: no line and the compares keep the limit
            assert_eq!(if asked { vec![true] } else { vec![] }, lines);
            let sites: Vec<u32> = day_end::DayEnd::KNOWN
                .sites
                .iter()
                .map(|s| IMAGE + s)
                .collect();
            assert_eq!(asked, game.writes.iter().any(|(a, _)| sites.contains(a)));
        }
    }

    #[test]
    fn the_games_files_stay_as_it_opens_them_on_drives_that_do_not_need_the_fix() {
        let fix = file_buffering::FileBuffering::KNOWN;
        for buffered in [true, false] {
            let start = Start {
                direct: None,
                compression: true,
                reporter_off: false,
                dlls_clean: false,
                content: Ok(None),
                no_day_end: false,
                buffered,
                skip: "",
            };
            let (at, call) = fix.checks[0];
            let mut memory = vec![0; at as usize + 64];
            let call = expect(call, IMAGE);
            memory[at as usize..][..call.len()].copy_from_slice(&call);
            let mut game = FakeGame::new(IMAGE, memory);
            let mut line = None;
            assert!(apply_all(&mut game, &start, &mut |id, l| {
                if id == "file_buffering" {
                    line = Some((matches!(l, Line::Applied), matches!(l, Line::Off)));
                }
            }));
            assert_eq!(Some((buffered, !buffered)), line);
            assert_eq!(buffered, !game.writes.is_empty());
        }
    }
}
