use crate::game::{Game, Outcome, check_all, d, h};

/// The game's tables and loops are sized for 61 species, and some are not checked at all. With more species in its data (the content folder's), it would write over other data or end with an unhandled exception. This widens every place the count is fixed
/// to `61 + names.len()` children: the fight list (a guard in a new page: a species from the 61st on never fights), the allocation id and the replica factory (the species after the 61 exist for the other players), the camouflage arrays, the pose and dog track
/// name tables (new ones in the page), the licence vector and the per-species animation table (which the game sizes at 65 entries, so never fewer). Child 61 is the game's "no species" value: `names[0]` is a placeholder that is never spawned, the new species follow.
/// Every place and every one of the 61 old names is checked before anything is written; the page is written first and the places in an order in which every prefix is safe for the 61 old species. On any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct SpeciesSlots {
    /// The names of the children from 61 on, as the game's name tables hold them (upper case: lower-cased they are the pose keys).
    pub names: &'static [&'static str],
    pub checks: &'static [(u32, &'static str)],
    /// The two name tables of the game (61 pointers each), read by the pose menu and the dog tracks; both are replaced by the page's.
    pub tables: [u32; 2],
    /// (child, old species) pairs: the pose menu names the child by the old species' name. The game loads a pose menu only for its own
    /// species' names, so a child without one of them shows none; with its kin's name it shows the kin's menu and poses.
    pub poses: &'static [(usize, usize)],
    /// The fight list's load, and the instruction after the 11 replaced bytes.
    pub fight: u32,
    pub fight_back: u32,
    /// The 6 places of the camouflage arrays: bound imm8, count imm32 and 12 * count disp32, twice.
    pub clothing: [u32; 6],
    /// The disp32 of the pose names' read and the imm8 of its loop's bound; the same for the dog tracks.
    pub trophy: [u32; 2],
    pub dog: [u32; 2],
    /// The imm8 of the licence vector's size.
    pub licences: u32,
    /// The animation table's resize: imm8, disp32 (16 * count), then three imm32.
    pub tracking: [u32; 5],
    pub factory: u32,
    pub alloc_id: u32,
}

/// The number the game was built for, and the one the animation table is never below.
const OLD: usize = 61;
const TRACKING_MIN: usize = 65;
/// The page: the fight guard (25 bytes), filler, then the name table at this offset.
const TABLE: usize = 32;
/// The bounds are imm8 values that sign-extend: at most 127 children.
const MAX: usize = 127;

/// The 61 names of the game's species, in order (checked against the game's own tables).
const OLD_NAMES: [&str; OLD] = [
    "WHITETAIL_DEER",
    "MULE_DEER",
    "TURKEY",
    "ROOSEVELT_ELK",
    "COYOTE",
    "FERAL_HOG",
    "BLACKTAIL_DEER",
    "PHEASANT",
    "MOOSE",
    "BLACK_BEAR",
    "WILD_BOAR",
    "ROE_DEER",
    "RED_DEER",
    "BROWN_BEAR",
    "RED_FOX",
    "MALLARD",
    "CANADA_GOOSE",
    "RABBIT",
    "REINDEER",
    "ALPINE_IBEX",
    "EUROPEAN_RABBIT",
    "RED_KANGAROO",
    "DOG_LABRADOR_RETRIEVER",
    "ARCTIC_FOX",
    "BISON",
    "SNOWSHOE_HARE",
    "SITKA_DEER",
    "PINTAIL",
    "AMERICAN_BLACK_DUCK",
    "GADWALL",
    "POLAR_BEAR",
    "SASQUATCH",
    "DOG_BLUETICK_COONHOUND",
    "PTARMIGAN_WILLOW",
    "PTARMIGAN_ROCK",
    "PTARMIGAN_WHITE_TAILED",
    "WOLF",
    "GRIZZLY_BEAR",
    "ROCKY_MOUNTAIN_ELK",
    "BIGHORN_SHEEP",
    "FERAL_GOAT",
    "DALL_SHEEP",
    "WATER_BUFFALO",
    "BOBCAT",
    "RUSA_DEER",
    "SAMBAR_DEER",
    "BANTENG",
    "MAGPIE_GOOSE",
    "DOG_GERMAN_POINTER",
    "LYNX_EURASIAN",
    "WEREWOLF",
    "SNOW_GOOSE",
    "PUMA",
    "ROEBIT",
    "AXIS_DEER",
    "FALLOW_DEER",
    "T_REX",
    "WOOD_GROUSE",
    "WENDIGO",
    "WOLVERINE",
    "MANDARIN_DUCK",
];

impl SpeciesSlots {
    /// Three new species at 62 to 64 (the placeholder at 61): 65 children, which the animation table's 65 entries hold.
    pub const KNOWN: Self = Self {
        names: &[
            "RESERVED_61",
            "COMMUNITY_62",
            "COMMUNITY_63",
            "COMMUNITY_64",
        ],
        checks: &[
            // the allocation id's chain of compares, and the function after it
            (
                2439664,
                "8B 81 1C 12 00 00 8B 40 04 8B 08 49 75 03 B0 06 C3 8B 08 49 83 F9 06 75 03",
            ),
            (2440330, "8B 00 48 83 F8 3C 0F 95 C0 FE C8 24 42 C3"),
            // the replica factory with its two jump tables
            (
                1365760,
                "0F B6 4C 24 04 8D 41 FF 83 F8 41 77 32 0F B6 80 @1365844 FF 24 85 @1365828 8B 4C 24 08 51 E8 FB 6F 1E 00 85 C0 74 16 83 C0 28 C2 08 00 8B 54 24 08 52 8D 41 FA E8 64 00 00 00 C2 08 00 33 C0 C2 08 00",
            ),
            (1365828, "@1365787 @1365823 @1365807 @1365823"),
            // the fight list's add, its constructor's count and loop
            (
                2520375,
                "8B 44 24 08 57 74 3C 83 B8 1C 12 00 00 00 74 1F 8B 80 1C 12 00 00 8B 40 04 8B 38 C1 E7 04 03 7C 24 08 8D 44 24 0C E8 8E E5 05 00 5F C2 08 00",
            ),
            (2518408, "6A 3D"),
            (2520226, "83 F8 3D 0F 82 E5 FC FF FF"),
            // the two camouflage arrays
            (
                1317012,
                "83 F8 3D 73 18 8D 54 24 2C 52 53 B9 3D 00 00 00 2B C8 56 E8 34 F5 0A 00 0F 57 C0 EB 2D 76 2B 8D 8F DC 02 00 00 3B CB",
            ),
            (
                1705772,
                "83 F8 3D 73 15 8D 4C 24 28 51 57 B9 3D 00 00 00 2B C8 56 E8 9C 06 05 00 EB 35 76 33 8D 8B DC 02 00 00 3B CF",
            ),
            // the pose names' read and loop, the dog tracks' read and loop
            (3468887, "8B 0C 85 @12831480"),
            (3466015, "83 F8 3D 0F 8C 8C FE FF FF"),
            (2715300, "8B 0C 8D @12831928"),
            (2715925, "83 F8 3D 0F 82 82 FD FF FF"),
            // the licence vector's size
            (
                1624531,
                "6A 3D 88 9D 70 01 00 00 89 9D 74 01 00 00 E8 0A 98 13 00",
            ),
            // the animation table's resize
            (3600160, "83 F8 41 76 35 8D 82 10 04 00 00 3B C1"),
            (3600220, "BA 41 00 00 00 2B D0 8B CE"),
            (3600249, "BA 41 00 00 00 2B D1 52 50"),
            (3600270, "BA 41 00 00 00 C1 F9 04 2B D1 C1 E2 04"),
        ],
        tables: [12831480, 12831928],
        // the reindeer, moose and roe deer clones of the Christmas content
        poses: &[(62, 18), (63, 8), (64, 11)],
        fight: 2520391,
        fight_back: 2520402,
        clothing: [1317014, 1317024, 1317045, 1705774, 1705784, 1705802],
        trophy: [3468890, 3466017],
        dog: [2715303, 2715927],
        licences: 1624532,
        tracking: [3600162, 3600167, 3600221, 3600250, 3600271],
        factory: 1365765,
        alloc_id: 2439664,
    };

    /// How many children the game has with this record's names.
    pub fn count(&self) -> usize {
        OLD + self.names.len()
    }

    /// The page: the fight guard, the name table (the 61 old pointers, then the new names'), the pose menu's table (the same, with the
    /// `poses` children pointing at their old species' names) and the strings. `image` and `page` place its absolute values.
    fn page_bytes(&self, image: u32, page: u32, old: &[u8]) -> Vec<u8> {
        let mut out = h("8B 80 1C 12 00 00 8B 40 04 8B 38 83 FF 3C 77 05 E9");
        // the placeholder 61 and every species past it: pop edi and return, the function's own exit; nothing is added (the list has the 61 entries 0 to 60)
        out.extend(d(image
            .wrapping_add(self.fight_back)
            .wrapping_sub(page.wrapping_add(21))));
        out.extend(h("5F C2 08 00"));
        out.resize(TABLE, 0xCC);
        out.extend(old);
        let mut strings = Vec::new();
        let base = TABLE + 8 * self.count();
        for name in self.names {
            out.extend(d(page.wrapping_add((base + strings.len()) as u32)));
            strings.extend(name.bytes());
            strings.push(0);
        }
        let mut poses = out[TABLE..].to_vec();
        for &(child, kin) in self.poses {
            poses.copy_within(4 * kin..4 * kin + 4, 4 * child);
        }
        out.extend(poses);
        out.extend(strings);
        out
    }

    /// The places to write, as offsets from the image, in the order to write them: every prefix is safe for the 61 old species.
    fn sites(&self, image: u32, page: u32) -> Vec<(u32, Vec<u8>)> {
        let n = self.count();
        let mut out = vec![(self.fight, {
            let mut jump = vec![0xE9];
            jump.extend(d(
                page.wrapping_sub(image.wrapping_add(self.fight).wrapping_add(5))
            ));
            jump.resize(11, 0x90);
            jump
        })];
        for (i, at) in self.clothing.iter().enumerate() {
            out.push((
                *at,
                match i % 3 {
                    0 => vec![n as u8],
                    1 => d(n as u32).to_vec(),
                    _ => d(12 * n as u32).to_vec(),
                },
            ));
        }
        let table = page.wrapping_add(TABLE as u32);
        out.push((self.trophy[0], d(table.wrapping_add(4 * n as u32)).to_vec()));
        out.push((self.trophy[1], vec![n as u8]));
        out.push((self.dog[0], d(table).to_vec()));
        out.push((self.dog[1], vec![n as u8]));
        out.push((self.licences, vec![n as u8]));
        let m = n.max(TRACKING_MIN);
        for (at, bytes) in self.tracking.iter().zip([
            vec![m as u8],
            d(16 * m as u32).to_vec(),
            d(m as u32).to_vec(),
            d(m as u32).to_vec(),
            d(m as u32).to_vec(),
        ]) {
            out.push((*at, bytes));
        }
        // the factory: id 1 the player, 6..n+5 an animal, else none; it also fixes the 65th species' id
        let mut factory = h("83 F9 01 74 11 83 F9 06 72 30 81 F9");
        factory.extend(d(n as u32 + 5));
        factory.extend(h("77 28 EB 16 90 90"));
        out.push((self.factory, factory));
        // the allocation id: the species + 5 for the 1..n, else 0
        let mut alloc = h("8B 81 1C 12 00 00 8B 40 04 8B 00 8D 48 FF 83 F9");
        alloc.push(n as u8 - 1);
        alloc.extend(h("77 03 04 05 C3 33 C0 C3"));
        out.push((self.alloc_id, alloc));
        out
    }

    /// Checks every place and every old name, then writes the page and the places; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        if self.names.is_empty() || self.count() > MAX {
            return Err("the number of species is not usable".into());
        }
        if self
            .poses
            .iter()
            .any(|&(child, kin)| child <= OLD || child >= self.count() || kin >= OLD)
        {
            return Err("a pose menu kin is not a new child and an old species".into());
        }
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let mut old = Vec::new();
        for table in self.tables {
            match game.read(image.wrapping_add(table), 4 * OLD) {
                Some(bytes) if old.is_empty() || bytes == old => old = bytes,
                Some(_) => return Err("the two name tables differ".into()),
                None => return Err("a name table could not be read".into()),
            }
        }
        for (i, name) in OLD_NAMES.iter().enumerate() {
            let pointer = u32::from_le_bytes(old[4 * i..4 * i + 4].try_into().unwrap());
            let mut text = name.as_bytes().to_vec();
            text.push(0);
            if game.read(pointer, text.len()).as_deref() != Some(&text[..]) {
                return Err(format!("name {i} is not {name}"));
            }
        }
        let size = self.page_bytes(image, 0, &old).len();
        let page = game.allocate(size, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &self.page_bytes(image, page, &old)) {
            return Err("the page could not be written".into());
        }
        for (at, bytes) in self.sites(image, page) {
            if !game.write(image.wrapping_add(at), &bytes) {
                return Err("a place could not be written".into());
            }
        }
        Ok(())
    }
}

/// The synthetic image of the recorded cases (tests_data/vectors/species.json) is this long: the checked places, the two tables and the strings of the 61 names at 32 bytes each from `STRINGS`.
#[cfg(test)]
pub const IMAGE_SIZE: usize = 13_100_000;
#[cfg(test)]
const STRINGS: usize = 13_000_000;

/// What the fix reads on an image at `image`, as (offset, bytes): its checked places, the two name tables and the 61 names' strings.
#[cfg(test)]
pub fn places(record: &SpeciesSlots, image: u32) -> Vec<(u32, Vec<u8>)> {
    use crate::game::expect;
    let mut out: Vec<(u32, Vec<u8>)> = record
        .checks
        .iter()
        .map(|(at, spec)| (*at, expect(spec, image)))
        .collect();
    let table: Vec<u8> = (0..OLD)
        .flat_map(|i| (image + (STRINGS + 32 * i) as u32).to_le_bytes())
        .collect();
    out.extend(record.tables.map(|at| (at, table.clone())));
    for (i, name) in OLD_NAMES.iter().enumerate() {
        out.push(((STRINGS + 32 * i) as u32, [name.as_bytes(), &[0]].concat()));
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use serde::Deserialize;

    const KNOWN: SpeciesSlots = SpeciesSlots::KNOWN;

    const NINE: [&str; 9] = [
        "RESERVED_61",
        "COMMUNITY_62",
        "COMMUNITY_63",
        "COMMUNITY_64",
        "COMMUNITY_65",
        "COMMUNITY_66",
        "COMMUNITY_67",
        "COMMUNITY_68",
        "COMMUNITY_69",
    ];

    #[derive(Deserialize)]
    struct Write {
        at: u32,
        hex: String,
    }

    #[derive(Deserialize)]
    struct Case {
        image: u32,
        page: u32,
        names: Vec<String>,
        allocated: usize,
        writes: Vec<Write>,
    }

    #[derive(Deserialize)]
    struct File {
        checks: Vec<(u32, String)>,
        slots: Vec<Case>,
    }

    fn file() -> File {
        serde_json::from_str(include_str!(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/tests_data/vectors/species.json"
        )))
        .unwrap()
    }

    fn game(record: &SpeciesSlots, image: u32) -> FakeGame {
        let mut memory = vec![0; IMAGE_SIZE];
        for (at, bytes) in places(record, image) {
            memory[at as usize..][..bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    #[test]
    fn the_checks_and_the_writes_are_the_recorded_ones_at_several_images_and_pages() {
        let file = file();
        assert_eq!(
            file.checks
                .iter()
                .map(|(a, s)| (*a, s.as_str()))
                .collect::<Vec<_>>(),
            KNOWN.checks
        );
        assert_eq!(4, file.slots.len());
        for case in &file.slots {
            // the recorded names: the placeholder, then the new ones
            let names: &'static [&'static str] = match case.names.len() {
                4 => KNOWN.names,
                9 => &NINE,
                n => panic!("no names for {n}"),
            };
            assert_eq!(case.names, names);
            let record = SpeciesSlots { names, ..KNOWN };
            let mut g = game(&record, case.image);
            g.page_at = case.page;
            g.page_memory = vec![0; 8192];
            assert_eq!(Ok(()), record.apply(&mut g), "{}", case.names.len());
            let written: Vec<(u32, String)> = g.writes.iter().map(|(a, b)| (*a, hex(b))).collect();
            let expected: Vec<(u32, String)> =
                case.writes.iter().map(|w| (w.at, w.hex.clone())).collect();
            assert_eq!(expected, written, "image {} page {}", case.image, case.page);
            assert_eq!(case.allocated, g.allocated);
            assert!(!g.last_writable);
        }
    }

    #[test]
    fn the_pose_menu_names_each_clone_by_its_kin_and_the_dog_tracks_keep_the_new_names() {
        for page_at in [PAGE, 1_048_576] {
            let mut g = game(&KNOWN, IMAGE);
            g.page_at = page_at;
            g.page_memory = vec![0; 8192];
            assert_eq!(Ok(()), KNOWN.apply(&mut g));
            assert_eq!(page_at, g.writes[0].0);
            assert_eq!(20, g.writes.len());
            let (page, bytes) = (g.writes[0].0, &g.writes[0].1);
            let at = |w: u32| {
                g.writes
                    .iter()
                    .find(|(a, _)| *a == IMAGE + w)
                    .unwrap()
                    .1
                    .clone()
            };
            let table = |w: u32| u32::from_le_bytes(at(w).try_into().unwrap()) - page;
            let name = |t: u32, i: usize| {
                let p = u32::from_le_bytes(bytes[t as usize + 4 * i..][..4].try_into().unwrap());
                if p.wrapping_sub(page) < bytes.len() as u32 {
                    let s = &bytes[(p - page) as usize..];
                    String::from_utf8(s[..s.iter().position(|&b| b == 0).unwrap()].to_vec())
                        .unwrap()
                } else {
                    OLD_NAMES[(p - IMAGE - STRINGS as u32) as usize / 32].to_string()
                }
            };
            let (poses, dogs) = (table(KNOWN.trophy[0]), table(KNOWN.dog[0]));
            for (child, pose, dog) in [
                (18, "REINDEER", "REINDEER"),
                (61, "RESERVED_61", "RESERVED_61"),
                (62, "REINDEER", "COMMUNITY_62"),
                (63, "MOOSE", "COMMUNITY_63"),
                (64, "ROE_DEER", "COMMUNITY_64"),
            ] {
                assert_eq!(
                    (pose, dog),
                    (name(poses, child).as_str(), name(dogs, child).as_str()),
                    "{child}"
                );
            }
        }
    }

    #[test]
    fn the_pose_kin_agree_with_the_species_kin_records() {
        // a static slice cannot be built from the records at compile time, so the two lists are kept equal here
        let from_records: Vec<(usize, usize)> = super::super::species_kin::SpeciesKin::KNOWN
            .records
            .iter()
            .flat_map(|r| r.kin.iter().map(|&k| (k as usize, r.own as usize)))
            .collect();
        assert_eq!(from_records, KNOWN.poses);
    }

    #[test]
    fn a_pose_kin_that_is_not_a_new_child_and_an_old_species_writes_nothing() {
        for poses in [&[(18, 8)][..], &[(62, 61)], &[(65, 18)], &[(61, 18)]] {
            let record = SpeciesSlots { poses, ..KNOWN };
            let mut g = game(&record, IMAGE);
            assert!(record.apply(&mut g).is_err(), "{poses:?}");
            assert!(g.writes.is_empty());
        }
    }

    #[test]
    fn the_fight_guard_leaves_for_the_placeholder_and_every_species_after_it() {
        let mut g = game(&KNOWN, IMAGE);
        assert_eq!(Ok(()), KNOWN.apply(&mut g));
        // `cmp edi, imm8; ja leave` after the three loads: the list has the entries 0 to OLD - 1
        let page = &g.writes[0].1;
        assert_eq!([0x83, 0xFF, (OLD - 1) as u8, 0x77], page[11..15]);
    }

    #[test]
    fn the_page_is_written_first_and_only_the_places_change_in_the_image() {
        let mut g = game(&KNOWN, IMAGE);
        let before = g.memory.clone();
        assert_eq!(Ok(()), KNOWN.apply(&mut g));
        assert_eq!(PAGE, g.writes[0].0);
        assert_eq!(20, g.writes.len());
        let touched: Vec<(usize, usize)> = g
            .writes
            .iter()
            .skip(1)
            .map(|(a, b)| ((*a - IMAGE) as usize, b.len()))
            .collect();
        for (i, byte) in before.iter().enumerate() {
            if !touched.iter().any(|(at, len)| (*at..at + len).contains(&i)) {
                assert_eq!(*byte, g.memory[i], "byte {i} changed");
            }
        }
        // the new species' name is in the page's table, after the 61 old pointers
        let page = g.page_memory.clone();
        let entry = TABLE + 4 * OLD;
        let p = u32::from_le_bytes(page[entry + 4..entry + 8].try_into().unwrap());
        let at = (p - PAGE) as usize;
        assert_eq!(b"COMMUNITY_62\0", &page[at..at + 13]);
        // the animation table keeps its 65 entries for 65 species
        assert_eq!(65, g.memory[KNOWN.tracking[0] as usize]);
    }

    #[test]
    fn the_animation_table_grows_past_65_species_only() {
        let record = SpeciesSlots {
            names: &["A", "B", "C", "D", "E", "F", "G", "H", "I"],
            ..KNOWN
        };
        let mut g = game(&record, IMAGE);
        assert_eq!(Ok(()), record.apply(&mut g));
        assert_eq!(70, g.memory[record.tracking[0] as usize]);
        assert_eq!(70, g.memory[record.licences as usize]);
    }

    #[test]
    fn any_other_value_in_any_checked_place_writes_nothing_at_all() {
        for image in [IMAGE, 134217728] {
            for (n, (at, spec)) in KNOWN.checks.iter().enumerate() {
                for i in 0..expect(spec, image).len() {
                    let mut g = game(&KNOWN, image);
                    g.memory[*at as usize + i] ^= 1;
                    assert_eq!(
                        Err(format!("check {} holds other values", n + 1)),
                        KNOWN.apply(&mut g)
                    );
                    assert!(g.writes.is_empty());
                    assert_eq!(0, g.allocated);
                }
            }
        }
    }

    #[test]
    fn a_changed_name_table_or_name_writes_nothing() {
        let mut differ = game(&KNOWN, IMAGE);
        differ.memory[KNOWN.tables[1] as usize] ^= 1;
        assert_eq!(
            Err("the two name tables differ".into()),
            KNOWN.apply(&mut differ)
        );
        let mut renamed = game(&KNOWN, IMAGE);
        renamed.memory[STRINGS + 32 * 18] = b'X';
        assert_eq!(
            Err("name 18 is not REINDEER".into()),
            KNOWN.apply(&mut renamed)
        );
        let mut shorter = game(&KNOWN, IMAGE);
        shorter.memory[STRINGS + 32 * 60 + 13] = b'X';
        assert_eq!(
            Err("name 60 is not MANDARIN_DUCK".into()),
            KNOWN.apply(&mut shorter)
        );
        for g in [&differ, &renamed, &shorter] {
            assert!(g.writes.is_empty());
            assert_eq!(0, g.allocated);
        }
    }

    #[test]
    fn another_exe_an_unreadable_image_and_an_unusable_count_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; IMAGE_SIZE]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            KNOWN.apply(&mut other)
        );
        let mut short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            KNOWN.apply(&mut short)
        );
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unknown)
        );
        for names in [&[][..], &["X"; 67][..]] {
            let record = SpeciesSlots { names, ..KNOWN };
            let mut g = game(&record, IMAGE);
            assert_eq!(
                Err("the number of species is not usable".into()),
                record.apply(&mut g)
            );
            assert!(g.writes.is_empty());
        }
        for g in [&other, &short, &unknown] {
            assert!(g.writes.is_empty());
            assert_eq!(0, g.allocated);
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_leave_the_image_as_it_was_until_the_page_is_in()
     {
        let mut no_page = game(&KNOWN, IMAGE);
        no_page.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".into()),
            KNOWN.apply(&mut no_page)
        );
        let mut no_write = game(&KNOWN, IMAGE);
        no_write.writes_allowed = 0;
        assert_eq!(
            Err("the page could not be written".into()),
            KNOWN.apply(&mut no_write)
        );
        for g in [&no_page, &no_write] {
            assert!(g.writes.iter().all(|(a, _)| *a == PAGE));
        }
        // the first place fails: the page alone is harmless
        let mut first = game(&KNOWN, IMAGE);
        first.writes_allowed = 1;
        assert_eq!(
            Err("a place could not be written".into()),
            KNOWN.apply(&mut first)
        );
        assert_eq!(1, first.writes.len());
    }
}
