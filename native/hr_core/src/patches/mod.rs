//! The fixes, one module each, applied in the order `GameProcess.Patch` used.
//!
//! Each module holds one record type with public fields (so a test can place it on a synthetic image), a `KNOWN` constant for the supported exe, and
//! `fn apply(&self, game: &mut impl Game, ..) -> Outcome`: `Ok(())` when applied, else the reason, and nothing written unless every check passed.

use crate::block::Line;
use crate::game::Game;

pub mod animation_list;
pub mod antler_location;
pub mod arrow_bone;
pub mod blind_seat;
pub mod body_remove;
pub mod box_announce;
pub mod built_in_sight;
pub mod caller_sender;
pub mod carcass_feeding;
pub mod coat_table;
pub mod collectable_pick;
pub mod confirm_score;
pub mod content_folder;
pub mod crash_redirect;
pub mod cupid_arrow;
pub mod day_end;
pub mod dead_bodies;
pub mod decompression;
pub mod decoy_message;
pub mod device_lost;
pub mod dog_answer;
pub mod dog_bird;
pub mod dog_in_blind;
pub mod dog_stay;
pub mod empty_ammo;
pub mod empty_fetch;
pub mod file_buffering;
pub mod flock_air;
pub mod flock_landing;
pub mod frameless_start;
pub mod goose_call;
pub mod goose_flocks;
pub mod guest_calls;
pub mod guest_clock;
pub mod help_hint;
pub mod hint_places;
pub mod hit_part;
pub mod host_answer;
pub mod host_patch;
pub mod item_position;
pub mod joint_guard;
pub mod keep_tracks;
pub mod key_bindings;
pub mod late_pong;
pub mod left_player;
pub mod lodge_far;
pub mod lodge_flag;
pub mod lodge_floor;
pub mod lodge_join;
pub mod lodge_recount;
pub mod lodge_visibility;
pub mod log_lock;
pub mod lost_page;
pub mod lost_track;
pub mod migration_spot;
pub mod mission_call;
pub mod overheating;
pub mod own_texts;
pub mod pellet_organs;
pub mod predator_self;
pub mod rabbit_sound;
pub mod rack_draw;
pub mod reindeer_herds;
pub mod remote_kill;
pub mod screen_ratio;
pub mod shot_scale;
pub mod shot_weapon_name;
pub mod small_turns;
pub mod sound_device;
pub mod spawn_fuel;
pub mod species_kin;
pub mod species_slots;
pub mod stand_outline;
pub mod stand_pickup;
pub mod stuck_death;
pub mod stuck_item_sound;
pub mod sunken_animals;
pub mod tent_lodge_access;
pub mod track_fade;
pub mod track_jam;
pub mod track_pick;
pub mod track_pictures;
pub mod trophy_drag;
#[cfg(test)]
mod vectors;
pub mod wide_view;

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
    /// The kin species get the antler colours of the species they are built on (`species_kin`); false only when the launch block turns it off.
    pub antler_colour: bool,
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
    // a fix the player leaves out is not even looked at
    macro_rules! fix {
        ($id:literal, $outcome:expr $(,)?) => {
            if start.skips($id) {
                report($id, Line::Skipped)
            } else {
                tell(report, $id, $outcome)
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
    fix!("rabbit_sound", rabbit_sound::RabbitSound::KNOWN.apply(game),);
    fix!("coat_table", coat_table::CoatTable::KNOWN.apply(game),);
    fix!("dog_answer", dog_answer::DogAnswer::KNOWN.apply(game),);
    fix!("cupid_arrow", cupid_arrow::CupidArrow::KNOWN.apply(game),);
    fix!(
        "built_in_sight",
        built_in_sight::BuiltInSight::KNOWN.apply(game),
    );
    fix!("joint_guard", joint_guard::JointGuard::KNOWN.apply(game),);
    fix!("empty_fetch", empty_fetch::EmptyFetch::KNOWN.apply(game),);
    fix!("body_remove", body_remove::BodyRemove::KNOWN.apply(game),);
    fix!("dog_bird", dog_bird::DogBird::KNOWN.apply(game),);
    fix!("dog_in_blind", dog_in_blind::DogInBlind::KNOWN.apply(game),);
    fix!(
        "shot_weapon_name",
        shot_weapon_name::ShotWeaponName::KNOWN.apply(game),
    );
    fix!("box_announce", box_announce::BoxAnnounce::KNOWN.apply(game),);
    fix!(
        "item_position",
        item_position::ItemPosition::KNOWN.apply(game),
    );
    fix!("help_hint", help_hint::HelpHint::KNOWN.apply(game),);
    fix!(
        "confirm_score",
        confirm_score::ConfirmScore::KNOWN.apply(game),
    );
    fix!(
        "predator_self",
        predator_self::PredatorSelf::KNOWN.apply(game),
    );
    fix!(
        "carcass_feeding",
        carcass_feeding::CarcassFeeding::KNOWN.apply(game),
    );
    fix!("rack_draw", rack_draw::RackDraw::KNOWN.apply(game));
    fix!(
        "pellet_organs",
        pellet_organs::PelletOrgans::KNOWN.apply(game),
    );
    fix!("hit_part", hit_part::HitPart::KNOWN.apply(game),);
    fix!("lodge_join", lodge_join::LodgeJoin::KNOWN.apply(game),);
    fix!("lodge_flag", lodge_flag::LodgeFlag::KNOWN.apply(game),);
    fix!("lodge_far", lodge_far::LodgeFar::KNOWN.apply(game),);
    fix!("lodge_floor", lodge_floor::LodgeFloor::KNOWN.apply(game),);
    fix!(
        "lodge_visibility",
        lodge_visibility::LodgeVisibility::KNOWN.apply(game),
    );
    fix!(
        "lodge_recount",
        lodge_recount::LodgeRecount::KNOWN.apply(game),
    );
    fix!("remote_kill", remote_kill::RemoteKill::KNOWN.apply(game),);
    fix!("stuck_death", stuck_death::StuckDeath::KNOWN.apply(game),);
    fix!("spawn_fuel", spawn_fuel::SpawnFuel::KNOWN.apply(game),);
    fix!(
        "tent_lodge_access",
        tent_lodge_access::TentLodgeAccess::KNOWN.apply(game),
    );
    fix!("lost_track", lost_track::LostTrack::KNOWN.apply(game),);
    fix!("track_jam", track_jam::TrackJam::KNOWN.apply(game),);
    fix!(
        "track_pictures",
        track_pictures::TrackPictures::KNOWN.apply(game),
    );
    fix!("track_pick", track_pick::TrackPick::KNOWN.apply(game),);
    fix!(
        "collectable_pick",
        collectable_pick::CollectablePick::KNOWN.apply(game),
    );
    fix!("hint_places", hint_places::HintPlaces::KNOWN.apply(game),);
    fix!(
        "migration_spot",
        migration_spot::MigrationSpot::KNOWN.apply(game),
    );
    fix!("shot_scale", shot_scale::ShotScale::KNOWN.apply(game),);
    fix!("small_turns", small_turns::SmallTurns::KNOWN.apply(game),);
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
    fix!("keep_tracks", keep_tracks::KeepTracks::KNOWN.apply(game),);
    fix!("trophy_drag", trophy_drag::TrophyDrag::KNOWN.apply(game),);
    fix!("arrow_bone", arrow_bone::ArrowBone::KNOWN.apply(game),);
    fix!("mission_call", mission_call::MissionCall::KNOWN.apply(game),);
    fix!(
        "decoy_message",
        decoy_message::DecoyMessage::KNOWN.apply(game),
    );
    fix!("stand_pickup", stand_pickup::StandPickup::KNOWN.apply(game),);
    fix!(
        "stand_outline",
        stand_outline::StandOutline::KNOWN.apply(game),
    );
    fix!("left_player", left_player::LeftPlayer::KNOWN.apply(game),);
    fix!("dead_bodies", dead_bodies::DeadBodies::KNOWN.apply(game),);
    fix!(
        "sunken_animals",
        sunken_animals::SunkenAnimals::KNOWN.apply(game),
    );
    fix!("overheating", overheating::Overheating::KNOWN.apply(game));
    fix!("dog_stay", dog_stay::DogStay::KNOWN.apply(game),);
    fix!(
        "stuck_item_sound",
        stuck_item_sound::StuckItemSound::KNOWN.apply(game),
    );
    if start.frameless {
        fix!(
            "frameless_start",
            frameless_start::FramelessStart::KNOWN.apply(game),
        );
    }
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
    // The content folder holds species the game cannot handle on its own (more than it was built for, built on another): it is mounted only when all three fixes for them applied, else the game starts without it.
    // Without a content folder, none of the three is applied.
    match &start.content {
        Ok(Some(folder)) => {
            // a species fix left out holds back the ones after it and the folder, as one that does not apply does
            let skipped = |id| {
                start
                    .skips(id)
                    .then(|| Err("skipped by the player's setting".into()))
            };
            let slots = skipped("species_slots")
                .unwrap_or_else(|| species_slots::SpeciesSlots::KNOWN.apply(game));
            let kin = if let Some(o) = skipped("species_kin") {
                o
            } else if slots.is_ok() {
                species_kin::SpeciesKin::KNOWN.apply(game, start.antler_colour)
            } else {
                Err("the species slots are not applied".into())
            };
            // the location is loaded only when the folder will be mounted: no species write without the rest
            let location = if let Some(o) = skipped("antler_location") {
                o
            } else if slots.is_ok() && kin.is_ok() {
                antler_location::AntlerLocation::KNOWN.apply(game)
            } else {
                Err("the species slots and kin are not both applied".into())
            };
            let missing = [&slots, &kin, &location]
                .into_iter()
                .find_map(|o| o.as_ref().err().cloned());
            fix!("species_slots", slots);
            fix!("species_kin", kin);
            fix!("antler_location", location);
            // the species fixes that did apply stay even when the content folder ends up not mounted: each is safe for the game's own species
            let mounted = skipped("content_folder").unwrap_or_else(|| match missing {
                None => content_folder::ContentFolder::KNOWN.apply(game, folder),
                Some(why) => Err(format!("the species fixes are not all applied: {why}")),
            });
            // our text file is in an archive of the folder: without the folder the game could not find it
            let texts = skipped("own_texts").unwrap_or_else(|| {
                if mounted.is_ok() {
                    own_texts::OwnTexts::KNOWN.apply(game)
                } else {
                    Err("the content folder is not mounted".into())
                }
            });
            fix!("content_folder", mounted);
            fix!("own_texts", texts);
        }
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
    fix!("guest_clock", guest_clock::GuestClock::KNOWN.apply(game),);
    fix!("guest_calls", guest_calls::GuestCalls::KNOWN.apply(game),);
    fix!(
        "caller_sender",
        caller_sender::CallerSender::KNOWN.apply(game),
    );
    fix!("late_pong", late_pong::LatePong::KNOWN.apply(game),);
    fix!("lost_page", lost_page::LostPage::KNOWN.apply(game),);
    fix!("device_lost", device_lost::DeviceLost::KNOWN.apply(game),);
    fix!("sound_device", sound_device::SoundDevice::KNOWN.apply(game),);
    fix!("wide_view", wide_view::WideView::KNOWN.apply(game),);
    fix!("host_answer", host_answer::HostAnswer::KNOWN.apply(game),);
    fix!(
        "flock_landing",
        flock_landing::FlockLanding::KNOWN.apply(game),
    );
    fix!("flock_air", flock_air::FlockAir::KNOWN.apply(game));
    fix!("goose_flocks", goose_flocks::GooseFlocks::KNOWN.apply(game),);
    fix!(
        "reindeer_herds",
        reindeer_herds::ReindeerHerds::KNOWN.apply(game),
    );
    fix!("empty_ammo", empty_ammo::EmptyAmmo::KNOWN.apply(game),);
    fix!("screen_ratio", screen_ratio::ScreenRatio::KNOWN.apply(game),);
    fix!("blind_seat", blind_seat::BlindSeat::KNOWN.apply(game),);
    fix!("log_lock", log_lock::LogLock::KNOWN.apply(game),);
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
            animation_list::AnimationList,
            arrow_bone::ArrowBone,
            blind_seat::BlindSeat,
            body_remove::BodyRemove,
            box_announce::BoxAnnounce,
            built_in_sight::BuiltInSight,
            caller_sender::CallerSender,
            carcass_feeding::CarcassFeeding,
            coat_table::CoatTable,
            confirm_score::ConfirmScore,
            cupid_arrow::CupidArrow,
            day_end::DayEnd,
            dead_bodies::DeadBodies,
            decoy_message::DecoyMessage,
            device_lost::DeviceLost,
            dog_answer::DogAnswer,
            dog_bird::DogBird,
            dog_in_blind::DogInBlind,
            dog_stay::DogStay,
            empty_ammo::EmptyAmmo,
            empty_fetch::EmptyFetch,
            flock_air::FlockAir,
            flock_landing::FlockLanding,
            frameless_start::FramelessStart,
            goose_flocks::GooseFlocks,
            guest_calls::GuestCalls,
            guest_clock::GuestClock,
            help_hint::HelpHint,
            hint_places::HintPlaces,
            hit_part::HitPart,
            host_answer::HostAnswer,
            item_position::ItemPosition,
            joint_guard::JointGuard,
            keep_tracks::KeepTracks,
            late_pong::LatePong,
            left_player::LeftPlayer,
            lodge_far::LodgeFar,
            lodge_flag::LodgeFlag,
            lodge_floor::LodgeFloor,
            lodge_join::LodgeJoin,
            lodge_recount::LodgeRecount,
            lodge_visibility::LodgeVisibility,
            lost_page::LostPage,
            lost_track::LostTrack,
            migration_spot::MigrationSpot,
            mission_call::MissionCall,
            overheating::Overheating,
            own_texts::OwnTexts,
            pellet_organs::PelletOrgans,
            predator_self::PredatorSelf,
            rabbit_sound::RabbitSound,
            rack_draw::RackDraw,
            reindeer_herds::ReindeerHerds,
            remote_kill::RemoteKill,
            shot_scale::ShotScale,
            file_buffering::FileBuffering,
            shot_weapon_name::ShotWeaponName,
            small_turns::SmallTurns,
            sound_device::SoundDevice,
            spawn_fuel::SpawnFuel,
            stand_outline::StandOutline,
            stand_pickup::StandPickup,
            stuck_death::StuckDeath,
            stuck_item_sound::StuckItemSound,
            sunken_animals::SunkenAnimals,
            tent_lodge_access::TentLodgeAccess,
            track_fade::TrackFade,
            track_jam::TrackJam,
            track_pick::TrackPick,
            track_pictures::TrackPictures,
            trophy_drag::TrophyDrag,
            wide_view::WideView,
        );
        fixes.push(fix(
            "content_folder",
            content_folder::ContentFolder::KNOWN.checks,
            |g| content_folder::ContentFolder::KNOWN.apply(g, b"C:\\content"),
        ));
        // the screen ratio applies only where the wide view fix already points the game's call away
        fixes.push(fix(
            "screen_ratio",
            screen_ratio::ScreenRatio::KNOWN.checks,
            |g| {
                let wide = wide_view::WideView::KNOWN.site as usize;
                g.memory[wide..wide + 5].copy_from_slice(&[0xE8, 0, 0, 0, 0]);
                screen_ratio::ScreenRatio::KNOWN.apply(g)
            },
        ));
        // the collectables' rule applies only where the track pick fix already jumps to its routine
        fixes.push(fix(
            "collectable_pick",
            collectable_pick::CollectablePick::KNOWN.checks,
            |g| {
                // its page at a free place of the image, and its jump to it
                let (pick, page) = (track_pick::TrackPick::KNOWN, IMAGE + 10_990_000);
                let written = pick.page(IMAGE, page);
                g.memory[10_990_000..10_990_000 + written.len()].copy_from_slice(&written);
                let (at, site) = (pick.site as usize, IMAGE + pick.site);
                let to = crate::game::rel(site, 5, page + track_pick::CODE + track_pick::GATE);
                g.memory[at] = 0xE9;
                g.memory[at + 1..at + 5].copy_from_slice(&to);
                g.memory[at + 5] = 0x90;
                collectable_pick::CollectablePick::KNOWN.apply(g)
            },
        ));
        // the species fixes read more than their table of checks (the name tables and the names), which `places` gives
        fixes.push(Fix {
            name: "species_slots",
            checks: species_slots::places(&species_slots::SpeciesSlots::KNOWN, IMAGE),
            apply: |g| species_slots::SpeciesSlots::KNOWN.apply(g),
        });
        fixes.push(Fix {
            name: "species_kin",
            checks: species_kin::SpeciesKin::KNOWN.places(IMAGE),
            apply: |g| species_kin::SpeciesKin::KNOWN.apply(g, true),
        });
        fixes.push(fix(
            "antler_location",
            antler_location::AntlerLocation::KNOWN.checks,
            |g| antler_location::AntlerLocation::KNOWN.apply(g),
        ));
        assert_eq!(fixes.len(), 78);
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
    /// An image that holds the places of the content folder fix and the three species fixes, and nothing else.
    fn content_game() -> FakeGame {
        let mut memory = vec![0u8; species_slots::IMAGE_SIZE];
        let mut places = species_slots::places(&species_slots::SpeciesSlots::KNOWN, IMAGE);
        places.extend(species_kin::SpeciesKin::KNOWN.places(IMAGE));
        for (at, spec) in antler_location::AntlerLocation::KNOWN
            .checks
            .iter()
            .chain(content_folder::ContentFolder::KNOWN.checks)
            .chain(own_texts::OwnTexts::KNOWN.checks)
        {
            places.push((*at, expect(spec, IMAGE)));
        }
        for (at, bytes) in places {
            memory[at as usize..][..bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(IMAGE, memory)
    }

    /// What `apply_all` reports for the content folder and the species fixes: id, kind and reason.
    fn species_report(
        game: &mut FakeGame,
        content: content_folder::Folder,
        antler_colour: bool,
    ) -> Vec<(String, char, String)> {
        let start = Start {
            direct: None,
            frameless: false,
            compression: true,
            reporter_off: false,
            dlls_clean: false,
            content,
            antler_colour,
            no_day_end: false,
            buffered: true,
            skip: "",
        };
        let mut lines = Vec::new();
        assert!(apply_all(game, &start, &mut |id, line| {
            let (kind, why) = match line {
                Line::Applied => ('a', String::new()),
                Line::NotApplied(why) => ('n', why.to_string()),
                Line::Off => ('o', String::new()),
                Line::Skipped => ('s', String::new()),
            };
            if id.starts_with("species_")
                || ["antler_location", "content_folder", "own_texts"].contains(&id)
            {
                lines.push((id.to_string(), kind, why));
            }
        }));
        lines
    }

    fn folder() -> content_folder::Folder {
        Ok(Some(b"C:\\content".to_vec()))
    }

    #[test]
    fn the_content_folder_is_mounted_after_all_three_species_fixes_applied() {
        let mut g = content_game();
        let report = species_report(&mut g, folder(), true);
        let ids: Vec<(&str, char)> = report.iter().map(|(i, k, _)| (i.as_str(), *k)).collect();
        assert_eq!(
            vec![
                ("species_slots", 'a'),
                ("species_kin", 'a'),
                ("antler_location", 'a'),
                ("content_folder", 'a'),
                ("own_texts", 'a')
            ],
            ids
        );
        // our file is put on the game's list only once the folder that holds it is mounted
        let list = IMAGE + own_texts::OwnTexts::KNOWN.site;
        let mount = IMAGE + content_folder::ContentFolder::KNOWN.site;
        assert!(
            g.writes.iter().position(|(a, _)| *a == mount).unwrap()
                < g.writes.iter().position(|(a, _)| *a == list).unwrap()
        );
        // the folder's site is the last of the four fixes' writes
        let site = IMAGE + content_folder::ContentFolder::KNOWN.site;
        let last = g.writes.iter().rposition(|(a, _)| *a == site).unwrap();
        let kin = IMAGE + species_kin::SpeciesKin::KNOWN.records[0].sites[0].at;
        let bound = IMAGE + antler_location::AntlerLocation::KNOWN.bound;
        assert!(g.writes.iter().position(|(a, _)| *a == kin).unwrap() < last);
        assert!(g.writes.iter().position(|(a, _)| *a == bound).unwrap() < last);
    }

    #[test]
    fn a_species_fix_that_does_not_apply_keeps_the_folder_unmounted_and_says_why() {
        let slots = species_slots::SpeciesSlots::KNOWN.checks[0].0 as usize;
        let kin = species_kin::SpeciesKin::KNOWN.records[0].sites[0].at as usize;
        let bound = antler_location::AntlerLocation::KNOWN.checks[1].0 as usize;
        for (broken, expected) in [
            (slots, ['n', 'n', 'n']),
            (kin, ['a', 'n', 'n']),
            (bound, ['a', 'a', 'n']),
        ] {
            let mut g = content_game();
            g.memory[broken] ^= 1;
            let report = species_report(&mut g, folder(), true);
            assert_eq!(
                expected.to_vec(),
                report[..3].iter().map(|r| r.1).collect::<Vec<_>>()
            );
            let (id, kind, why) = &report[3];
            assert_eq!(("content_folder", 'n'), (id.as_str(), *kind));
            assert!(
                why.starts_with("the species fixes are not all applied: "),
                "{why}"
            );
            assert_eq!(
                (
                    "own_texts".to_string(),
                    'n',
                    "the content folder is not mounted".to_string()
                ),
                report[4]
            );
            let list = IMAGE + own_texts::OwnTexts::KNOWN.site;
            assert!(g.writes.iter().all(|(a, _)| *a != list));
            // the game's folder site is untouched: the game starts without the content
            let site = IMAGE + content_folder::ContentFolder::KNOWN.site;
            assert!(g.writes.iter().all(|(a, _)| *a != site));
            // nor is the antler location loaded when the fixes before it are not applied
            if broken != bound {
                let at = IMAGE + antler_location::AntlerLocation::KNOWN.bound;
                assert!(g.writes.iter().all(|(a, _)| *a != at));
            }
        }
        // the kin fix does not even try without the slots
        let mut g = content_game();
        g.memory[slots] ^= 1;
        let report = species_report(&mut g, folder(), true);
        assert_eq!("the species slots are not applied", report[1].2);
        let kin_site = IMAGE + species_kin::SpeciesKin::KNOWN.records[0].sites[0].at;
        assert!(g.writes.iter().all(|(a, _)| *a != kin_site));
    }

    #[test]
    fn the_kin_species_are_in_the_room_the_slots_make() {
        let count = species_slots::SpeciesSlots::KNOWN.count();
        // the placeholder child is the first of the new ids; a kin species is one after it
        let placeholder = count - species_slots::SpeciesSlots::KNOWN.names.len();
        for kin in species_kin::SpeciesKin::KNOWN
            .records
            .iter()
            .flat_map(|r| r.kin)
        {
            let kin = usize::from(*kin);
            assert!(kin > placeholder && kin < count, "{kin}");
        }
    }

    #[test]
    fn without_a_usable_content_folder_no_species_fix_is_applied() {
        for (content, folder) in [
            (Ok(None), ('o', "")),
            (Err("no short name".to_string()), ('n', "no short name")),
        ] {
            let mut g = content_game();
            let report = species_report(&mut g, content, true);
            let kinds: Vec<char> = report.iter().map(|r| r.1).collect();
            assert_eq!(vec!['o', 'o', 'o', folder.0, 'o'], kinds);
            assert_eq!(folder.1, report[3].2);
            let sites = [
                species_slots::SpeciesSlots::KNOWN.fight,
                species_kin::SpeciesKin::KNOWN.records[0].sites[0].at,
                antler_location::AntlerLocation::KNOWN.bound,
                content_folder::ContentFolder::KNOWN.site,
                own_texts::OwnTexts::KNOWN.site,
            ];
            assert!(g.writes.iter().all(|(a, _)| !sites.contains(&(*a - IMAGE))));
            assert_eq!(0, g.allocated);
        }
    }

    #[test]
    fn the_launch_blocks_colour_flag_leaves_one_place_out_of_the_kin_fix() {
        let (mut with, mut without) = (content_game(), content_game());
        species_report(&mut with, folder(), true);
        let report = species_report(&mut without, folder(), false);
        assert_eq!('a', report[3].1);
        assert_eq!(with.writes.len() - 1, without.writes.len());
        let colour = IMAGE
            + species_kin::SpeciesKin::KNOWN
                .records
                .iter()
                .flat_map(|r| r.sites)
                .find(|s| s.colour)
                .unwrap()
                .at;
        assert!(with.writes.iter().any(|(a, _)| *a == colour));
        assert!(without.writes.iter().all(|(a, _)| *a != colour));
    }

    #[test]
    fn the_screen_ratio_is_applied_after_the_wide_view_and_only_with_it() {
        let (wide, ratio) = (wide_view::WideView::KNOWN, screen_ratio::ScreenRatio::KNOWN);
        for (broken, skip) in [(false, ""), (true, ""), (false, "wide_view")] {
            let mut memory = vec![0u8; species_slots::IMAGE_SIZE];
            for (at, spec) in wide.checks.iter().chain(ratio.checks) {
                let bytes = expect(spec, IMAGE);
                memory[*at as usize..][..bytes.len()].copy_from_slice(&bytes);
            }
            if broken {
                memory[wide.checks[0].0 as usize] ^= 1;
            }
            let start = Start {
                direct: None,
                frameless: false,
                compression: true,
                reporter_off: false,
                dlls_clean: false,
                content: Ok(None),
                antler_colour: true,
                no_day_end: false,
                buffered: true,
                skip,
            };
            let mut lines = Vec::new();
            assert!(apply_all(
                &mut FakeGame::new(IMAGE, memory),
                &start,
                &mut |id, line| {
                    if id == "wide_view" || id == "screen_ratio" {
                        let why = match line {
                            Line::Applied => String::new(),
                            Line::NotApplied(why) => why.to_string(),
                            Line::Skipped => "skipped".to_string(),
                            _ => "off".to_string(),
                        };
                        lines.push((id, why));
                    }
                }
            ));
            let expected = if skip == "wide_view" {
                [
                    ("wide_view", "skipped"),
                    ("screen_ratio", "the wide view patch is not applied"),
                ]
            } else if broken {
                [
                    ("wide_view", "check 1 holds other values"),
                    ("screen_ratio", "the wide view patch is not applied"),
                ]
            } else {
                [("wide_view", ""), ("screen_ratio", "")]
            };
            assert_eq!(
                expected.map(|(id, why)| (id, why.to_string())).to_vec(),
                lines
            );
        }
    }

    #[test]
    fn the_end_of_day_moves_only_when_the_start_asks_for_it() {
        for asked in [false, true] {
            let mut memory = vec![0u8; species_slots::IMAGE_SIZE];
            for (at, spec) in day_end::DayEnd::KNOWN.checks {
                let bytes = expect(spec, IMAGE);
                memory[*at as usize..][..bytes.len()].copy_from_slice(&bytes);
            }
            let mut game = FakeGame::new(IMAGE, memory);
            let start = Start {
                direct: None,
                frameless: false,
                compression: true,
                reporter_off: false,
                dlls_clean: false,
                content: Ok(None),
                antler_colour: true,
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
                frameless: false,
                compression: true,
                reporter_off: false,
                dlls_clean: false,
                content: Ok(None),
                antler_colour: true,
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
