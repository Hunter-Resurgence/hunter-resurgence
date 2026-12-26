mod stubs;

use crate::game::{Game, Outcome, expect, rel};
use stubs::{Asm, COATS, FACTOR_DATA, FACTORS, PAIRS, WHITE_AT, WHITE_EXPECT};

/// A species of the content folder that is built on one of the game's own (its model, antlers and scoring are that species') is not that species for the game: the places that test for the game's own id send any other id down the generic path (the
/// antler skeleton of another class whose tines never match, the generic antler colours, another circumference rule, the estimate of another species, no skull price for a male, no migration while unspawned, the wariness of another species). At each
/// place the compare and its conditional jump are replaced by a jump to a stub in a new page; the stub compares with the game's own id and every kin id and goes where the game would go for its own, or on the original way. One place leaves the compared
/// register to a path that counts on it being the game's own id, so the stub sets it first (the pin); one writes the colour white for the kin ids (the look). Every kin also gets the places where ids from data are compared
/// (caller and scent areas, greeting calls, the dog's tracking list); the moose's kin get white antlers (the darkening factors are two values in the page, 0 for the kin) and the roe's the replace-texture flag for one coat.
/// The kin ids are ids the species fixes (`species_slots`) made room for: this applies only after them. Every place is checked before anything is written; the page first, the places last; on any other exe or any other value nothing is written.
/// The electronic caller reaches none of the built species: the game has no caller add-on for the reindeer, the moose or the roe deer. Hand callers, scents and greeting calls do.
#[derive(Debug, Clone, Copy)]
pub struct SpeciesKin {
    pub records: &'static [Record],
}

/// One game species and the new species built on it.
#[derive(Debug, Clone, Copy)]
pub struct Record {
    /// The game's own id, and the ids built on it.
    pub own: u8,
    pub kin: &'static [u8],
    pub sites: &'static [Site],
    /// The wariness place: a call of the game's species test (offset, its bytes, where it goes on).
    pub call: Option<(u32, &'static str, u32)>,
    /// The places that compare ids from data (the same for every record that has them).
    pub pairs: bool,
    /// The moose's antlers are white (no tint, no fade, no spots) for the kin.
    pub white: bool,
    /// The kin's replace-texture flag follows the coat of the roe's heavy look.
    pub coat: bool,
    /// The population setup sends the game's own unspawned animals to migrate by comparing their type with the species' name (the reindeer).
    pub named: bool,
}

/// What the own-id way needs before it, if anything.
#[derive(Debug, Clone, Copy)]
pub enum Tail {
    None,
    /// Code run before the own way for every id, when the way uses the compared register as the id.
    Pin(&'static str),
    /// Code run before the own way for the kin ids only.
    Look(&'static str),
}

/// One place: the bytes of the compare and its jump (the checked bytes, at least 5), the compare's first bytes without its immediate, where the game goes for its own id and where otherwise (offsets from the image), and the code the
/// own-id way needs.
#[derive(Debug, Clone, Copy)]
pub struct Site {
    pub at: u32,
    pub expect: &'static str,
    pub compare: &'static str,
    pub own: u32,
    pub other: u32,
    pub tail: Tail,
    /// The antler colour place, which the start can leave out.
    pub colour: bool,
}

const fn site(
    at: u32,
    expect: &'static str,
    compare: &'static str,
    own: u32,
    other: u32,
    tail: Tail,
    colour: bool,
) -> Site {
    Site {
        at,
        expect,
        compare,
        own,
        other,
        tail,
        colour,
    }
}

/// The colour a roe's tine gets when it is white: RGB (1, 1, 1) written to the colour the place holds in ebx.
const WHITE: &str = "C7 03 00 00 80 3F C7 43 04 00 00 80 3F C7 43 08 00 00 80 3F";

const REINDEER: Record = Record {
    own: 18,
    kin: &[62],
    sites: &[
        // the antler skeleton's class by the species id
        site(
            2306066,
            "83 F8 12 0F 84 89 01 00 00",
            "83 F8",
            2306468,
            2306075,
            Tail::None,
            false,
        ),
        // the antler colours
        site(
            2334186,
            "83 FE 12 0F 85 03 02 00 00",
            "83 FE",
            2334195,
            2334710,
            Tail::None,
            true,
        ),
        // the circumference rule, whose own-id way counts its loop from the register
        site(
            2336222,
            "83 F8 12 0F 85 E9 00 00 00",
            "83 F8",
            2336231,
            2336464,
            Tail::Pin("B8 12 00 00 00"),
            false,
        ),
        // the score estimate by the catalogue id
        site(
            2274736,
            "83 FF 12 75 10",
            "83 FF",
            2274741,
            2274757,
            Tail::None,
            false,
        ),
        // the confirm page's skull price, a compare with a field of the kill's species
        site(
            1476452,
            "83 7A 5C 12 75 05",
            "83 7A 5C",
            1476458,
            1476463,
            Tail::None,
            false,
        ),
        // the migration of an unspawned animal
        site(
            2485925,
            "83 FA 12 75 10",
            "83 FA",
            2485930,
            2485946,
            Tail::None,
            false,
        ),
    ],
    call: None,
    pairs: true,
    white: false,
    coat: false,
    named: true,
};

const MOOSE: Record = Record {
    own: 8,
    kin: &[63],
    // the confirm page's skull price
    sites: &[site(
        1476530,
        "83 7A 5C 08 75 05",
        "83 7A 5C",
        1476536,
        1476541,
        Tail::None,
        false,
    )],
    // the trophy score's wariness
    call: Some((2253845, "6A 08 8B C2 E8 62 5D 03 00", 2253854)),
    pairs: true,
    white: true,
    coat: false,
    named: false,
};

const ROE: Record = Record {
    own: 11,
    kin: &[64],
    sites: &[
        // the antler skeleton's class (the other way is the reindeer's place)
        site(
            2305968,
            "83 F8 0B 75 5D",
            "83 F8",
            2305973,
            2306066,
            Tail::None,
            false,
        ),
        // the coronets, which draw random numbers
        site(
            2310521,
            "83 FE 0B 75 1B",
            "83 FE",
            2310526,
            2310553,
            Tail::None,
            false,
        ),
        // the point count: the flags are the result, so both ways are the same place
        site(
            2319044,
            "83 7C 24 2C 0B",
            "83 7C 24 2C",
            2319049,
            2319049,
            Tail::None,
            false,
        ),
        // the minimum size of a male's antlers (a jump when equal)
        site(
            2319517,
            "83 FB 0B 74 70",
            "83 FB",
            2319634,
            2319522,
            Tail::None,
            false,
        ),
        // the colour table (the other way is the reindeer's place): it decides the colour score
        site(
            2333924,
            "83 FE 0B 0F 85 FD 00 00 00",
            "83 FE",
            2333933,
            2334186,
            Tail::None,
            false,
        ),
        // the colour score from the table's index; the kin's tines are white
        site(
            2334969,
            "83 FE 0B 75 27",
            "83 FE",
            2334974,
            2335013,
            Tail::Look(WHITE),
            false,
        ),
        // the confirm page's skull price
        site(
            1476478,
            "83 7A 5C 0B 75 05",
            "83 7A 5C",
            1476484,
            1476489,
            Tail::None,
            false,
        ),
    ],
    call: Some((2253898, "6A 0B 8B C2 E8 2D 5D 03 00", 2253907)),
    pairs: true,
    white: false,
    coat: true,
    named: false,
};

/// Where the game files the antler features of each species when it loads them: the shipped code takes the species' key from its type file, which a species built on the moose or the roe deer keeps at its base's, so its
/// antlers replaced the base's and its own id had no antler maker (the game crashes on the first such bull or buck). The key is the species' own id instead, the same value for every game species. Written whenever a species
/// with places that compare ids from data is applied, so for every kin (the reindeer's type file already holds its own id: nothing changes for it).
const FEATURE_AT: u32 = 2560714;
const FEATURE_EXPECT: &str = "8B 44 24 20 8B 68 04";
const FEATURE_NEW: &str = "8B 44 24 20 8B 28 4D";

/// Where the population setup compares the type with the reindeer's name to send its unspawned animals to migrate: `cmp edx, [eax]; sete bl`, and where it goes on.
const MIGRATE_AT: u32 = 2553240;
const MIGRATE_EXPECT: &str = "3B 10 0F 94 C3";
const MIGRATE_BACK: u32 = 2553245;

/// What `plan` gives: the page's bytes, the places to check (offsets from the image and the bytes) and the places to write, in order.
struct Plan {
    page: Vec<u8>,
    checks: Vec<(u32, Vec<u8>)>,
    writes: Vec<(u32, Vec<u8>)>,
}

/// A place: its check, its stub (built at the page's end) and the jump that replaces it.
fn place(plan: &mut Plan, a: &mut Asm, image: u32, at: u32, hex: &str, build: &dyn Fn(&mut Asm)) {
    let bytes = expect(hex, image);
    let start = a.here();
    build(a);
    let mut jump = vec![0xE9];
    jump.extend(rel(image.wrapping_add(at), 5, start));
    jump.resize(bytes.len(), 0x90);
    plan.checks.push((at, bytes));
    plan.writes.push((at, jump));
}

impl SpeciesKin {
    /// The reindeer, the moose and the roe deer, each with the one new species built on it.
    pub const KNOWN: Self = Self {
        records: &[REINDEER, MOOSE, ROE],
    };

    /// The page and the places: per record its compare places and its call, then the places that compare ids from data, the moose's colour, the coat places and where the antler features are filed. The sizes do not depend on `image` or `page`.
    fn plan(&self, image: u32, page: u32, colour: bool) -> Plan {
        let mut plan = Plan {
            page: Vec::new(),
            checks: Vec::new(),
            writes: Vec::new(),
        };
        let mut a = Asm {
            base: page,
            out: Vec::new(),
        };
        let data = self.records.iter().any(|r| r.white).then(|| {
            a.raw(FACTOR_DATA);
            page
        });
        for r in self.records {
            for s in r.sites.iter().filter(|s| colour || !s.colour) {
                place(&mut plan, &mut a, image, s.at, s.expect, &|a| {
                    stubs::compare(a, image, s, r)
                });
            }
            if let Some((at, hex, back)) = r.call {
                place(&mut plan, &mut a, image, at, hex, &|a| {
                    stubs::call(a, image, r, back)
                });
            }
        }
        let pairs: Vec<(u8, u8)> = self
            .records
            .iter()
            .filter(|r| r.pairs)
            .flat_map(|r| r.kin.iter().map(|k| (r.own, *k)))
            .collect();
        if !pairs.is_empty() {
            for p in &PAIRS {
                place(&mut plan, &mut a, image, p.at, p.expect, &|a| {
                    stubs::pair(a, image, p, &pairs)
                });
            }
        }
        if let (Some(data), Some(r)) = (data, self.records.iter().find(|r| r.white)) {
            place(&mut plan, &mut a, image, WHITE_AT, WHITE_EXPECT, &|a| {
                stubs::white(a, image, r.kin, data)
            });
            for (at, was, off) in FACTORS {
                plan.checks
                    .push((at, image.wrapping_add(was).to_le_bytes().to_vec()));
                plan.writes
                    .push((at, data.wrapping_add(off).to_le_bytes().to_vec()));
            }
        }
        if let Some(r) = self.records.iter().find(|r| r.coat) {
            for c in &COATS {
                place(&mut plan, &mut a, image, c.at, c.expect, &|a| {
                    stubs::coat(a, image, c, r.kin)
                });
            }
        }
        if let Some(r) = self.records.iter().find(|r| r.named) {
            place(&mut plan, &mut a, image, MIGRATE_AT, MIGRATE_EXPECT, &|a| {
                stubs::named(a, image, r.kin, MIGRATE_BACK)
            });
        }
        if !pairs.is_empty() {
            plan.checks
                .push((FEATURE_AT, expect(FEATURE_EXPECT, image)));
            plan.writes.push((FEATURE_AT, expect(FEATURE_NEW, image)));
        }
        plan.page = a.out;
        plan
    }

    /// The places this start checks, as offsets from the image and the bytes they hold on an image at `image`.
    #[cfg(test)]
    pub fn places(&self, image: u32) -> Vec<(u32, Vec<u8>)> {
        self.plan(image, 0, true).checks
    }

    /// Checks every place, then writes the page and the places; nothing is written unless every check passed. `colour`: also the antler colour place.
    pub fn apply(&self, game: &mut impl Game, colour: bool) -> Outcome {
        // a kin id is above the own id, and its R0 (id + 1) must fit the signed imm8 of the compares
        if self
            .records
            .iter()
            .any(|r| r.kin.is_empty() || r.kin.iter().any(|k| *k <= r.own || *k >= 0x7F))
        {
            return Err("the species ids are not usable".into());
        }
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        let plan = self.plan(image, 0, colour);
        for (i, (at, bytes)) in plan.checks.iter().enumerate() {
            let Some(found) = game.read(image.wrapping_add(*at), bytes.len()) else {
                return Err(format!("check {} could not be read", i + 1));
            };
            if found != *bytes {
                return Err(format!("check {} holds other values", i + 1));
            }
        }
        // the page is also written by the moose's stub (its two factors)
        let page = game.allocate(plan.page.len(), self.records.iter().any(|r| r.white));
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        let plan = self.plan(image, page, colour);
        if !game.write(page, &plan.page) {
            return Err("the stubs could not be written".into());
        }
        for (at, bytes) in &plan.writes {
            if !game.write(image.wrapping_add(*at), bytes) {
                return Err("a place could not be written".into());
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::h;
    use serde::Deserialize;
    use std::collections::BTreeMap;

    const KNOWN: SpeciesKin = SpeciesKin::KNOWN;
    const IMAGE_SIZE: usize = 3_000_000;

    #[derive(Deserialize)]
    struct Write {
        at: u32,
        hex: String,
    }

    #[derive(Deserialize)]
    struct Case {
        image: u32,
        page: u32,
        /// The base species of each kin id.
        bases: BTreeMap<String, u8>,
        tint: bool,
        allocated: usize,
        writable: bool,
        writes: Vec<Write>,
    }

    #[derive(Deserialize)]
    struct File {
        kin_checks: Vec<(u32, String)>,
        kin: Vec<Case>,
    }

    fn game(record: &SpeciesKin, image: u32) -> FakeGame {
        let mut memory = vec![0; IMAGE_SIZE];
        for (at, bytes) in record.places(image) {
            memory[at as usize..][..bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    /// The known records with the kin ids of a recorded case, each id under its base species (a record with no id is left out).
    fn with_ids(bases: &BTreeMap<String, u8>) -> SpeciesKin {
        let records: Vec<Record> = [REINDEER, MOOSE, ROE]
            .into_iter()
            .filter_map(|r| {
                let kin: Vec<u8> = bases
                    .iter()
                    .filter(|(_, base)| **base == r.own)
                    .map(|(id, _)| id.parse().unwrap())
                    .collect();
                (!kin.is_empty()).then(|| Record {
                    kin: Box::leak(kin.into_boxed_slice()),
                    ..r
                })
            })
            .collect();
        SpeciesKin {
            records: Box::leak(records.into_boxed_slice()),
        }
    }

    fn only(records: &'static [Record]) -> SpeciesKin {
        SpeciesKin { records }
    }

    fn jump_target(at: u32, bytes: &[u8]) -> u32 {
        at.wrapping_add(5)
            .wrapping_add(u32::from_le_bytes(bytes[1..5].try_into().unwrap()))
    }

    #[test]
    fn the_places_and_the_writes_are_the_recorded_ones_at_several_images_pages_and_ids() {
        let file: File = serde_json::from_str(include_str!(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/tests_data/vectors/species.json"
        )))
        .unwrap();
        assert_eq!(
            file.kin_checks,
            KNOWN
                .places(IMAGE)
                .iter()
                .map(|(at, b)| (*at, hex(b)))
                .collect::<Vec<_>>()
        );
        assert_eq!(7, file.kin.len());
        for case in &file.kin {
            let record = with_ids(&case.bases);
            let mut g = game(&record, case.image);
            g.page_at = case.page;
            assert_eq!(Ok(()), record.apply(&mut g, case.tint));
            let written: Vec<(u32, String)> = g.writes.iter().map(|(a, b)| (*a, hex(b))).collect();
            let expected: Vec<(u32, String)> =
                case.writes.iter().map(|w| (w.at, w.hex.clone())).collect();
            assert_eq!(expected, written, "image {} page {}", case.image, case.page);
            assert_eq!(case.allocated, g.allocated);
            assert_eq!(case.writable, g.last_writable);
        }
    }

    #[test]
    fn each_compare_place_jumps_to_a_stub_that_takes_the_own_way_for_every_id_and_only_the_places_change()
     {
        let mut g = game(&KNOWN, IMAGE);
        let before = g.memory.clone();
        assert_eq!(Ok(()), KNOWN.apply(&mut g, true));
        assert_eq!(PAGE, g.writes[0].0);
        for r in KNOWN.records {
            for s in r.sites {
                let (at, bytes) = g
                    .writes
                    .iter()
                    .find(|(a, _)| *a == IMAGE + s.at)
                    .unwrap_or_else(|| panic!("no write at {}", s.at));
                assert_eq!(h(s.expect).len(), bytes.len());
                assert_eq!(0xE9, bytes[0]);
                assert!(bytes[5..].iter().all(|b| *b == 0x90));
                // the jump lands in the page, where a compare of the game's own id comes first, then the kin id's
                let target = jump_target(*at, bytes);
                let stub = &g.page_memory[(target - PAGE) as usize..];
                let compare = h(s.compare);
                let step = compare.len() + 7;
                assert_eq!(&compare[..], &stub[..compare.len()]);
                assert_eq!(r.own, stub[compare.len()]);
                assert_eq!(&compare[..], &stub[step..step + compare.len()]);
                assert_eq!(r.kin[0], stub[step + compare.len()]);
                // the own id's jump goes to the game's own way (or to a pin); a kin id's too unless the kin has code of its own
                let lands = |at: usize| {
                    let end = target + (at + 6) as u32;
                    end.wrapping_add(u32::from_le_bytes(stub[at + 2..at + 6].try_into().unwrap()))
                };
                let jcc = compare.len() + 1;
                match s.tail {
                    Tail::None => {
                        assert_eq!(IMAGE + s.own, lands(jcc));
                        assert_eq!(IMAGE + s.own, lands(step + jcc));
                    }
                    Tail::Pin(_) => assert_eq!(lands(jcc), lands(step + jcc)),
                    Tail::Look(_) => {
                        assert_eq!(IMAGE + s.own, lands(jcc));
                        assert!(lands(step + jcc) >= PAGE);
                    }
                }
                // and the other way is the last jump
                let last = &stub[2 * step..];
                assert_eq!(0xE9, last[0]);
                assert_eq!(IMAGE + s.other, jump_target(target + 2 * step as u32, last));
            }
        }
        // only the checked places changed
        let places = KNOWN.places(IMAGE);
        for (i, byte) in before.iter().enumerate() {
            let touched = places
                .iter()
                .any(|(at, b)| (*at as usize..*at as usize + b.len()).contains(&i));
            if !touched {
                assert_eq!(*byte, g.memory[i], "byte {i} changed");
            }
        }
    }

    #[test]
    fn the_migration_compare_sets_bl_for_the_reindeer_and_each_kin_and_goes_on_after_the_shipped_sete()
     {
        let mut g = game(&only(&[REINDEER]), IMAGE);
        assert_eq!(Ok(()), only(&[REINDEER]).apply(&mut g, true));
        let (_, jump) = g
            .writes
            .iter()
            .find(|(a, _)| *a == IMAGE + MIGRATE_AT)
            .unwrap();
        let stub = jump_target(IMAGE + MIGRATE_AT, jump);
        let page = &g.writes[0];
        let code = &page.1[(stub - page.0) as usize..][..17];
        // cmp edx,[eax]; je L; cmp edx,63 (62's R0); je L; L: sete bl; jmp back
        assert_eq!("3B10740583FA3F74000F94C3", hex(&code[..12]));
        assert_eq!(IMAGE + MIGRATE_BACK, jump_target(stub + 12, &code[12..17]));
    }

    /// The other tests build their image from the checks, so a place at a wrong offset passes them all; the game's own bytes at
    /// every place (read once from the exe at its own base, never generated from this code) catch it.
    #[test]
    fn every_place_holds_its_expected_bytes_in_the_games_exe() {
        #[derive(Deserialize)]
        struct Exe {
            base: u32,
            places: Vec<(u32, String)>,
        }
        let exe: Exe = serde_json::from_str(include_str!(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/tests_data/vectors/species_kin_exe.json"
        )))
        .unwrap();
        let places = KNOWN.places(exe.base);
        assert_eq!(places.len(), exe.places.len());
        for (at, bytes) in places {
            let (_, recorded) = exe
                .places
                .iter()
                .find(|(a, _)| *a == at)
                .unwrap_or_else(|| panic!("no exe bytes recorded at {at}"));
            assert_eq!(*recorded, hex(&bytes), "place {at}");
        }
    }

    #[test]
    fn no_two_places_overlap() {
        let mut places = KNOWN.places(IMAGE);
        places.sort_by_key(|(at, _)| *at);
        for w in places.windows(2) {
            assert!(w[0].0 as usize + w[0].1.len() <= w[1].0 as usize, "{w:?}");
        }
        assert_eq!(27, places.len());
    }

    #[test]
    fn the_pin_sets_the_register_to_the_own_id_before_the_own_way() {
        let mut g = game(&KNOWN, IMAGE);
        assert_eq!(Ok(()), KNOWN.apply(&mut g, true));
        let pinned = REINDEER
            .sites
            .iter()
            .find(|s| matches!(s.tail, Tail::Pin(_)))
            .unwrap();
        let (at, jump) = g
            .writes
            .iter()
            .find(|(a, _)| *a == IMAGE + pinned.at)
            .unwrap();
        let target = jump_target(*at, jump);
        let stub = &g.page_memory[(target - PAGE) as usize..];
        // two compares of 2 + 1 bytes + 6 of the jump, the jump to the other way, then the pin and the jump to the own way
        let pin = 2 * (3 + 6) + 5;
        assert_eq!(&h("B8 12 00 00 00 E9")[..], &stub[pin..pin + 6]);
        // the own-way jumps of both compares land on the pin
        for compare in 0..2 {
            let end = target + (compare * 9 + 9) as u32;
            let jcc = &stub[compare * 9 + 5..compare * 9 + 9];
            assert_eq!(
                target + pin as u32,
                end.wrapping_add(u32::from_le_bytes(jcc.try_into().unwrap()))
            );
        }
    }

    #[test]
    fn the_roe_colour_place_writes_white_for_the_kin_only() {
        let mut g = game(&KNOWN, IMAGE);
        assert_eq!(Ok(()), KNOWN.apply(&mut g, true));
        let look = ROE
            .sites
            .iter()
            .find(|s| matches!(s.tail, Tail::Look(_)))
            .unwrap();
        let (at, jump) = g
            .writes
            .iter()
            .find(|(a, _)| *a == IMAGE + look.at)
            .unwrap();
        let stub = &g.page_memory[(jump_target(*at, jump) - PAGE) as usize..];
        // two compares, the jump to the other way, then the look (RGB 1.0 three times) and the jump to the own way
        let at = 2 * (3 + 6) + 5;
        let white = h(WHITE);
        assert_eq!(&white[..], &stub[at..at + white.len()]);
        assert_eq!(0xE9, stub[at + white.len()]);
        assert_eq!(h("0000803F"), white[2..6]);
    }

    #[test]
    fn every_kin_gets_the_places_that_compare_ids_from_data_and_only_the_moose_a_writable_page() {
        let mut moose = game(&only(&[MOOSE]), IMAGE);
        assert_eq!(Ok(()), only(&[MOOSE]).apply(&mut moose, true));
        assert!(moose.last_writable);
        // the factors are the first bytes of the page: 0.5 and 0.8, and the three multipliers read them
        assert_eq!(h(FACTOR_DATA), moose.page_memory[..8]);
        for (at, _, off) in FACTORS {
            let (_, bytes) = moose.writes.iter().find(|(a, _)| *a == IMAGE + at).unwrap();
            assert_eq!((PAGE + off).to_le_bytes().to_vec(), *bytes);
        }
        let mut roe = game(&only(&[ROE]), IMAGE);
        assert_eq!(Ok(()), only(&[ROE]).apply(&mut roe, true));
        assert!(!roe.last_writable);
        let mut reindeer = game(&only(&[REINDEER]), IMAGE);
        assert_eq!(Ok(()), only(&[REINDEER]).apply(&mut reindeer, true));
        assert!(!reindeer.last_writable);
        // the reindeer: its six places, the three data-keyed places, the migration's name compare, the features' place and the page; no colour, no coat
        assert_eq!(12, reindeer.writes.len());
        assert!(
            reindeer
                .writes
                .iter()
                .any(|(a, _)| *a == IMAGE + MIGRATE_AT)
        );
        for g in [&moose, &roe] {
            assert!(g.writes.iter().all(|(a, _)| *a != IMAGE + MIGRATE_AT));
        }
        for p in &PAIRS {
            for g in [&moose, &roe, &reindeer] {
                assert!(g.writes.iter().any(|(a, _)| *a == IMAGE + p.at));
            }
        }
        assert!(roe.writes.iter().any(|(a, _)| *a == IMAGE + COATS[0].at));
        assert!(moose.writes.iter().all(|(a, _)| *a != IMAGE + COATS[0].at));
        assert!(roe.writes.iter().all(|(a, _)| *a != IMAGE + WHITE_AT));
        // every kin files its antler features under its own id (the reindeer's type file already holds its own id, so nothing changes for it)
        for g in [&moose, &roe, &reindeer] {
            assert!(g.writes.contains(&(IMAGE + FEATURE_AT, h(FEATURE_NEW))));
        }
    }

    #[test]
    fn without_the_colour_place_it_is_neither_checked_nor_written() {
        let mut g = game(&KNOWN, IMAGE);
        let colour = REINDEER.sites.iter().find(|s| s.colour).unwrap().at;
        g.memory[colour as usize] ^= 1;
        let full = {
            let mut with = game(&KNOWN, IMAGE);
            assert_eq!(Ok(()), KNOWN.apply(&mut with, true));
            with.writes.len()
        };
        assert_eq!(Ok(()), KNOWN.apply(&mut g, false));
        assert_eq!(full - 1, g.writes.len());
        assert!(g.writes.iter().all(|(a, _)| *a != IMAGE + colour));
        let mut with = game(&KNOWN, IMAGE);
        with.memory[colour as usize] ^= 1;
        assert_eq!(
            Err("check 2 holds other values".into()),
            KNOWN.apply(&mut with, true)
        );
    }

    #[test]
    fn any_other_value_in_any_checked_place_writes_nothing_at_all() {
        for image in [IMAGE, 134217728] {
            for (n, (at, bytes)) in KNOWN.places(image).iter().enumerate() {
                for i in 0..bytes.len() {
                    let mut g = game(&KNOWN, image);
                    g.memory[*at as usize + i] ^= 1;
                    assert_eq!(
                        Err(format!("check {} holds other values", n + 1)),
                        KNOWN.apply(&mut g, true)
                    );
                    assert!(g.writes.is_empty());
                    assert_eq!(0, g.allocated);
                }
            }
        }
    }

    #[test]
    fn another_exe_an_unreadable_image_and_unusable_ids_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; IMAGE_SIZE]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            KNOWN.apply(&mut other, true)
        );
        let mut short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            KNOWN.apply(&mut short, true)
        );
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unknown, true)
        );
        for kin in [&[][..], &[18], &[127], &[17]] {
            let mut g = game(&KNOWN, IMAGE);
            let records: &'static [Record] =
                Box::leak(Box::new([Record { kin, ..REINDEER }, MOOSE, ROE]));
            assert_eq!(
                Err("the species ids are not usable".into()),
                SpeciesKin { records }.apply(&mut g, true)
            );
            assert!(g.writes.is_empty());
        }
        for g in [&other, &short, &unknown] {
            assert!(g.writes.is_empty());
            assert_eq!(0, g.allocated);
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_leave_the_places_as_they_were() {
        let mut no_page = game(&KNOWN, IMAGE);
        no_page.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".into()),
            KNOWN.apply(&mut no_page, true)
        );
        let mut no_stubs = game(&KNOWN, IMAGE);
        no_stubs.writes_allowed = 0;
        assert_eq!(
            Err("the stubs could not be written".into()),
            KNOWN.apply(&mut no_stubs, true)
        );
        let mut no_place = game(&KNOWN, IMAGE);
        no_place.writes_allowed = 1;
        assert_eq!(
            Err("a place could not be written".into()),
            KNOWN.apply(&mut no_place, true)
        );
        for g in [&no_page, &no_stubs, &no_place] {
            assert!(g.writes.iter().all(|(a, _)| *a == PAGE));
        }
    }
}
