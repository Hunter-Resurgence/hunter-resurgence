//! The fixes against the recorded cases in `tests_data/vectors`: synthetic images that satisfy each fix's checks, then the same image with one byte changed, no page,
//! fewer writes allowed and writes that do not land, plus whole starts. The cases were recorded from the launcher's C# fixes, last at commit f0b29c4a: a fix must give the same outcome and reason, writes in order and allocations.
//! The recorder is not in the repository, so a change to a recorded fix means editing its cases by hand and adding tests of its own (done for `shot_weapon_name.json` and its part of `full.json`). Later fixes have no cases.

use serde::Deserialize;

use super::{Direct, Start, apply_all};
use crate::block::Line;
use crate::fake::FakeGame;
use crate::game::{Outcome, h};

#[derive(Deserialize)]
struct Case {
    fix: String,
    name: String,
    image: u32,
    memory_len: usize,
    /// The image's non-zero bytes before the run, by offset from the image base.
    regions: Vec<Bytes>,
    page_at: u32,
    can_allocate: bool,
    writes_allowed: Option<usize>,
    lost: Option<usize>,
    args: serde_json::Value,
    result: Option<String>,
    /// By address.
    writes: Vec<Bytes>,
    allocated: usize,
    last_writable: bool,
}

#[derive(Deserialize)]
struct Bytes {
    at: u32,
    hex: String,
}

fn cases(json: &str) -> Vec<Case> {
    serde_json::from_str(json).expect("the cases are not valid")
}

fn game(case: &Case) -> FakeGame {
    let mut memory = vec![0; case.memory_len];
    for region in &case.regions {
        let bytes = h(&region.hex);
        memory[region.at as usize..][..bytes.len()].copy_from_slice(&bytes);
    }
    let mut game = FakeGame::new(case.image, memory);
    game.page_at = case.page_at;
    game.can_allocate = case.can_allocate;
    game.writes_allowed = case.writes_allowed.unwrap_or(usize::MAX);
    game.lost = case.lost;
    game
}

fn text<'a>(case: &'a Case, key: &str) -> &'a str {
    case.args[key]
        .as_str()
        .unwrap_or_else(|| panic!("{}: no text {key}", case.name))
}

fn flag(case: &Case, key: &str) -> bool {
    case.args[key]
        .as_bool()
        .unwrap_or_else(|| panic!("{}: no flag {key}", case.name))
}

fn apply(case: &Case, game: &mut FakeGame) -> Outcome {
    match case.fix.as_str() {
        "log_lock" => super::log_lock::LogLock::KNOWN.apply(game),
        "host_patch" => super::host_patch::HostPatch::KNOWN.apply(
            game,
            text(case, "canonical"),
            text(case, "name"),
        ),
        "goose_call" => super::goose_call::GooseCall::KNOWN.apply(game),
        "rabbit_sound" => super::rabbit_sound::RabbitSound::KNOWN.apply(game),
        "coat_table" => super::coat_table::CoatTable::KNOWN.apply(game),
        "dog_answer" => super::dog_answer::DogAnswer::KNOWN.apply(game),
        "lodge_join" => super::lodge_join::LodgeJoin::KNOWN.apply(game),
        "remote_kill" => super::remote_kill::RemoteKill::KNOWN.apply(game),
        "key_bindings" => super::key_bindings::KeyBindings::KNOWN.apply(game),
        "joint_guard" => super::joint_guard::JointGuard::KNOWN.apply(game),
        "help_hint" => super::help_hint::HelpHint::KNOWN.apply(game),
        "confirm_score" => super::confirm_score::ConfirmScore::KNOWN.apply(game),
        "predator_self" => super::predator_self::PredatorSelf::KNOWN.apply(game),
        "empty_fetch" => super::empty_fetch::EmptyFetch::KNOWN.apply(game),
        "shot_weapon_name" => super::shot_weapon_name::ShotWeaponName::KNOWN.apply(game),
        "rack_draw" => super::rack_draw::RackDraw::KNOWN.apply(game),
        "pellet_organs" => super::pellet_organs::PelletOrgans::KNOWN.apply(game),
        "lodge_flag" => super::lodge_flag::LodgeFlag::KNOWN.apply(game),
        "lodge_far" => super::lodge_far::LodgeFar::KNOWN.apply(game),
        "lodge_visibility" => super::lodge_visibility::LodgeVisibility::KNOWN.apply(game),
        "lodge_recount" => super::lodge_recount::LodgeRecount::KNOWN.apply(game),
        "spawn_fuel" => super::spawn_fuel::SpawnFuel::KNOWN.apply(game),
        "shot_scale" => super::shot_scale::ShotScale::KNOWN.apply(game),
        "frameless_start" => super::frameless_start::FramelessStart::KNOWN.apply(game),
        "crash_redirect" => super::crash_redirect::CrashRedirect::KNOWN.apply(
            game,
            text(case, "host"),
            flag(case, "dlls_clean"),
        ),
        "decompression" => super::decompression::Decompression::KNOWN.apply(game),
        other => panic!("{}: unknown fix {other}", case.name),
    }
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02X}")).collect()
}

fn same_writes(case: &Case, game: &FakeGame) {
    let written: Vec<(u32, String)> = game
        .writes
        .iter()
        .map(|(at, bytes)| (*at, hex(bytes)))
        .collect();
    let expected: Vec<(u32, String)> = case
        .writes
        .iter()
        .map(|w| (w.at, hex(&h(&w.hex))))
        .collect();
    assert_eq!(
        written, expected,
        "{} {}: the writes differ",
        case.fix, case.name
    );
}

fn check(id: &str, json: &str) {
    let cases = cases(json);
    assert!(!cases.is_empty(), "{id}: no cases");
    for case in &cases {
        assert_eq!(case.fix, id, "{}: a case of another fix", case.name);
        let mut game = game(case);
        let outcome = apply(case, &mut game);
        assert_eq!(
            outcome.err(),
            case.result,
            "{id} {}: the outcome differs",
            case.name
        );
        same_writes(case, &game);
        assert_eq!(
            game.allocated, case.allocated,
            "{id} {}: the allocated size differs",
            case.name
        );
        assert_eq!(
            game.last_writable, case.last_writable,
            "{id} {}: the page's protection differs",
            case.name
        );
    }
}

macro_rules! fixes {
    ($($id:ident),* $(,)?) => {
        $(
            #[test]
            fn $id() {
                check(stringify!($id), json(stringify!($id)));
            }
        )*

        fn json(id: &str) -> &'static str {
            match id {
                $(stringify!($id) => include_str!(concat!(env!("CARGO_MANIFEST_DIR"), "/tests_data/vectors/", stringify!($id), ".json")),)*
                other => panic!("no vectors for {other}"),
            }
        }
    };
}

fixes!(
    log_lock,
    host_patch,
    goose_call,
    rabbit_sound,
    coat_table,
    dog_answer,
    lodge_join,
    remote_kill,
    key_bindings,
    joint_guard,
    help_hint,
    confirm_score,
    predator_self,
    empty_fetch,
    shot_weapon_name,
    rack_draw,
    pellet_organs,
    lodge_flag,
    lodge_far,
    lodge_visibility,
    lodge_recount,
    spawn_fuel,
    shot_scale,
    frameless_start,
    crash_redirect,
    decompression,
);

/// A fix applied to the image of its `applied at 4194304` case, which the caller can ask for every read and write.
pub(super) fn applied(id: &str) -> FakeGame {
    let case = cases(json(id))
        .into_iter()
        .find(|c| c.name == "applied at 4194304")
        .unwrap_or_else(|| panic!("{id}: no applied case"));
    let mut game = game(&case);
    assert_eq!(apply(&case, &mut game), Ok(()), "{id}: does not apply");
    game
}

/// A start that asks for everything reports every fix module of `mod.rs` by its name, so none drops out of `apply_all` unnoticed.
#[test]
fn every_fix_is_part_of_a_start() {
    let case = cases(include_str!(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/tests_data/vectors/full.json"
    )))
    .into_iter()
    .find(|c| c.args["direct"].is_object() && c.result.is_none())
    .expect("full: no direct start that is not refused");
    let direct = &case.args["direct"];
    let start = Start {
        direct: Some(Direct {
            canonical: direct["canonical"].as_str().expect("no canonical name"),
            host: direct["host"].as_str().expect("no host"),
        }),
        frameless: true,
        compression: true,
        reporter_off: true,
        dlls_clean: true,
        content: Ok(None),
        antler_colour: true,
        no_day_end: true,
        buffered: true,
        skip: "",
    };
    let mut reported = Vec::new();
    assert!(apply_all(&mut game(&case), &start, &mut |id, _| {
        reported.push(id)
    }));
    reported.sort_unstable();
    let mut modules: Vec<&str> = include_str!("mod.rs")
        .lines()
        .filter_map(|l| l.strip_prefix("pub mod ")?.strip_suffix(';'))
        .collect();
    modules.sort_unstable();
    assert_eq!(modules, reported);
}

/// A start whose skip list names every fix writes nothing but the host patch, and reports each one as skipped: a registration that ignores the player's setting shows here.
#[test]
fn a_start_writes_nothing_for_a_skipped_fix() {
    let case = cases(include_str!(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/tests_data/vectors/full.json"
    )))
    .into_iter()
    .find(|c| c.args["direct"].is_object() && c.result.is_none())
    .expect("full: no direct start that is not refused");
    let direct = &case.args["direct"];
    let canonical = direct["canonical"].as_str().expect("no canonical name");
    let host = direct["host"].as_str().expect("no host");
    let every_fix = include_str!("mod.rs")
        .lines()
        .filter_map(|l| l.strip_prefix("pub mod ")?.strip_suffix(';'))
        .collect::<Vec<_>>()
        .join(",");
    let start = Start {
        direct: Some(Direct { canonical, host }),
        frameless: true,
        compression: true,
        reporter_off: true,
        dlls_clean: true,
        content: Ok(Some(b"C:\\content".to_vec())),
        antler_colour: true,
        no_day_end: true,
        buffered: true,
        skip: &every_fix,
    };
    let mut skipped = game(&case);
    assert!(apply_all(&mut skipped, &start, &mut |id, line| {
        let expected = matches!(
            (id, &line),
            ("host_patch", Line::Applied) | (_, Line::Skipped)
        );
        assert!(expected, "{id} is not skipped");
    }));
    let mut host_only = game(&case);
    crate::patches::host_patch::HostPatch::KNOWN
        .apply(&mut host_only, canonical, host)
        .expect("the host patch does not apply");
    assert_eq!(skipped.writes, host_only.writes);
}

/// Whole starts on one image that holds the recorded fixes' places (later fixes stay unapplied on it): the same writes in the same order, and a refused host patch stops the start with its reason.
#[test]
fn full() {
    let cases = cases(include_str!(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/tests_data/vectors/full.json"
    )));
    assert!(!cases.is_empty(), "full: no cases");
    for case in &cases {
        let direct = case.args["direct"].as_object().map(|d| Direct {
            canonical: d["canonical"].as_str().expect("no canonical name"),
            host: d["host"].as_str().expect("no host"),
        });
        let start = Start {
            direct,
            frameless: flag(case, "frameless"),
            compression: flag(case, "compression"),
            reporter_off: flag(case, "reporter_off"),
            dlls_clean: flag(case, "dlls_clean"),
            content: Ok(None),
            antler_colour: true,
            no_day_end: false,
            buffered: true,
            skip: "",
        };
        let mut game = game(case);
        let mut refused = None;
        let started = apply_all(&mut game, &start, &mut |id, line| {
            if let ("host_patch", Line::NotApplied(why)) = (id, line) {
                refused = Some(why.to_string());
            }
        });
        assert_eq!(
            started,
            case.result.is_none(),
            "full {}: the start differs",
            case.name
        );
        assert_eq!(
            refused, case.result,
            "full {}: the refusal differs",
            case.name
        );
        same_writes(case, &game);
        assert_eq!(
            game.allocated, case.allocated,
            "full {}: the allocated size differs",
            case.name
        );
    }
}
