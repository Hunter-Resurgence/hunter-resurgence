use crate::game::{Game, Outcome, check_all, d, h, rel};

/// A multiplayer game names another player's item by its position in the copy of his item list. A player whose game did not announce items he added (see `box_announce`) sends positions past the end of that copy, and four places of the game use them unchecked:
/// placing the item in the world writes past the end and then reads address 0; the list of slot changes and the setting of one item's slot (an item moved, a feeder's state) write past the end; asking an item's id (a baited animal hit, the position out of the animal's state) reads past the end.
/// Each is pointed at a routine in a page of the game's memory that leaves such a position out: the item is not placed, or that one slot is not set, or the id is empty, which its one caller finds no feeder for; positions inside the list go the game's way. (The weapon's name in the shot line is part of `shot_weapon_name`.)
/// The routines keep the registers and the stack the game relies on; every place is checked before anything is written; on any other exe or any other value nothing is written.
/// Only positions past the end are stopped: one inside a shifted list still names another item (a wrong item or name, missing clothes), which only `box_announce` in that player's game prevents.
#[derive(Debug, Clone, Copy)]
pub struct ItemPosition {
    pub place: u32,
    pub place_back: u32,
    pub slot: u32,
    pub slot_back: u32,
    /// Where the slot change's loop goes on with the next change.
    pub slot_next: u32,
    /// The function that sets one item's slot.
    pub set: u32,
    pub set_back: u32,
    /// The function that gives one item's id as text; `handler` is what its first instructions push.
    pub get: u32,
    pub get_back: u32,
    pub handler: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl ItemPosition {
    pub const KNOWN: Self = Self {
        place: 852704,
        place_back: 852709,
        slot: 853310,
        slot_back: 853316,
        slot_next: 853339,
        set: 853776,
        set_back: 853783,
        get: 853936,
        get_back: 853943,
        handler: 8744505,
        checks: &[
            // the start of the placing: the position (first argument), the record size and the list's start
            (
                852704,
                "8B 44 24 04 53 8B D8 69 DB EC 00 00 00 55 8B E9 03 5D 18 56 8B 74 24 14 57 8D 7B 58 B9 10 00 00 00 F3 A5",
            ),
            // its end: six arguments
            (852911, "C2 18 00"),
            // the whole of the slot changes: the list's start, the loop and both writes
            (
                853264,
                "8B 48 60 3B 48 64 0F 84 81 00 00 00 8B 48 54 56 8B 70 50 3B F1 74 75 2B CE C1 F9 03 33 D2 57 85 C9 74 35 8B 48 50 8D 34 D1 8B 0E 8B 76 04 69 C9 EC 00 00 00 03 48 60 42 89 71 10 8B 48 50 8B 4C D1 F8 8B B8 84 00 00 00 89 0C B7 8B 48 54 2B 48 50 C1 F9 03 3B D1 72 CB 8B 50 50 8B 70 54 3B D6 74 1D 8B CE 3B F6 74 14 8B 39 89 3A 8B 79 04 89 7A 04 83 C1 08 83 C2 08 3B CE 75 EC 89 50 54 8B 50 48 8D 48 48 8B 42 3C 5F 5E FF E0 5E C3",
            ),
            // the whole of the setting of one slot: position, list's start, record size, the write and two arguments
            (
                853776,
                "8B 44 24 04 8B 49 18 69 C0 EC 00 00 00 8B 54 24 08 89 54 08 10 C2 08 00",
            ),
            // asking one item's id: its first instructions, the read at the position, and its end (two arguments: where the text goes, the position)
            (853936, "6A FF 68 @8744505"),
            (
                853999,
                "8B 8C 24 D0 00 00 00 69 C9 EC 00 00 00 C7 84 24 C4 00 00 00 01 00 00 00 8B 56 18 8B 44 11 0C",
            ),
            (854177, "C2 08 00"),
        ],
    };

    /// The size of the four routines: the placing's, the slot changes', the one slot's, then the id's.
    pub const SIZE: usize = Self::PLACE + Self::SLOT + Self::SET + Self::GET;
    const PLACE: usize = 35;
    const SLOT: usize = 29;
    const SET: usize = 37;
    const GET: usize = 58;

    /// The routines for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        fn jump(c: &mut Vec<u8>, page: u32, to: u32) {
            let at = page.wrapping_add(c.len() as u32);
            c.push(0xE9);
            c.extend(rel(at, 5, to));
        }
        let mut c = Vec::with_capacity(Self::SIZE);
        // the placing (`ecx` the list, its bounds at `+18h` and `+1Ch`): position * record size against the list's length, unsigned, an overflow counting as past the end; else return at once, the arguments taken off
        c.extend(h(
            "8B442404 69C0EC000000 7014 8B511C 2B5118 39D0 730A 8B442404 53",
        ));
        jump(&mut c, page, image.wrapping_add(self.place_back));
        c.extend(h("C21800"));
        // the slot change (`eax` the list's owner, the bounds at `+60h` and `+64h`; `ecx` the position, `edx` the count of changes done, `edi` free in the loop): a position past the end goes to the next change
        c.extend(h("8B7864 2B7860 69C9EC000000 7009 39F9 7305"));
        jump(&mut c, page, image.wrapping_add(self.slot_back));
        c.push(0x42);
        jump(&mut c, page, image.wrapping_add(self.slot_next));
        // the one slot (`ecx` the list, the position the first of two arguments; `edx` is loaded again by the game): the same test as the placing
        c.extend(h(
            "8B442404 69C0EC000000 7016 8B511C 2B5118 39D0 730C 8B442404 8B4918",
        ));
        jump(&mut c, page, image.wrapping_add(self.set_back));
        c.extend(h("C20800"));
        // one item's id (`ecx` the list; the arguments are where the text goes and the position): past the end, the text is made empty
        c.extend(h(
            "8B442408 69C0EC000000 7016 8B511C 2B5118 39D0 730C 6AFF 68",
        ));
        c.extend(d(image.wrapping_add(self.handler)));
        jump(&mut c, page, image.wrapping_add(self.get_back));
        c.extend(h("8B442404 C60000 C7401000000000 C740140F000000 C20800"));
        c
    }

    /// Checks every place, then writes the routines and points the four sites at them; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let page = game.allocate(Self::SIZE, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &self.code(image, page)) {
            return Err("the routines could not be written".into());
        }
        for (done, (site, to, len)) in [
            (self.place, page, self.place_back - self.place),
            (
                self.slot,
                page.wrapping_add(Self::PLACE as u32),
                self.slot_back - self.slot,
            ),
            (
                self.set,
                page.wrapping_add((Self::PLACE + Self::SLOT) as u32),
                self.set_back - self.set,
            ),
            (
                self.get,
                page.wrapping_add((Self::PLACE + Self::SLOT + Self::SET) as u32),
                self.get_back - self.get,
            ),
        ]
        .into_iter()
        .enumerate()
        {
            let site = image.wrapping_add(site);
            let mut bytes = vec![0xE9];
            bytes.extend(rel(site, 5, to));
            bytes.resize(len as usize, 0x90);
            if !game.write(site, &bytes) {
                return Err(format!(
                    "a jump to the routines could not be written; {done} of 4 places are guarded"
                ));
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;

    const KNOWN: ItemPosition = ItemPosition::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 1_000_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn le(v: u32) -> String {
        v.to_le_bytes().iter().map(|b| format!("{b:02X}")).collect()
    }

    /// The routines as literal bytes; every image- and page-dependent field is worked out from the addresses.
    fn routines(image: u32, page: u32) -> Vec<u8> {
        // a jump whose next instruction is at `end` of the page, to `to` of the image
        let jump = |end: u32, to: u32| le((image + to).wrapping_sub(page + end));
        h(&format!(
            "8B442404 69C0EC000000 7014 8B511C 2B5118 39D0 730A 8B442404 53 E9{place} C21800 \
             8B7864 2B7860 69C9EC000000 7009 39F9 7305 E9{slot} 42 E9{next} \
             8B442404 69C0EC000000 7016 8B511C 2B5118 39D0 730C 8B442404 8B4918 E9{set} C20800 \
             8B442408 69C0EC000000 7016 8B511C 2B5118 39D0 730C 6AFF 68{handler} E9{get} \
             8B442404 C60000 C7401000000000 C740140F000000 C20800",
            place = jump(32, 852709),
            slot = jump(35 + 23, 853316),
            next = jump(35 + 29, 853339),
            set = jump(35 + 29 + 34, 853783),
            handler = le(image + 8744505),
            get = jump(35 + 29 + 37 + 34, 853943),
        ))
    }

    #[test]
    fn the_routines_are_these_bytes_at_any_base_with_the_page_above_or_below() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864), (134217728, 268435456)] {
            assert_eq!(routines(image, page), KNOWN.code(image, page));
            assert_eq!(ItemPosition::SIZE, routines(image, page).len());
        }
    }

    #[test]
    fn the_replaced_bytes_and_where_the_routines_go_on_are_the_games() {
        let (at, expected) = KNOWN.checks[0];
        assert_eq!(852704, at);
        assert_eq!(h("8B442404 53"), h(expected)[..5]);
        let (at, expected) = KNOWN.checks[2];
        let changes = h(expected);
        assert_eq!(h("69C9EC000000"), changes[(853310 - at) as usize..][..6]);
        // the next change starts with the loop's end test
        assert_eq!(h("8B4854 2B4850"), changes[(853339 - at) as usize..][..6]);
        let (at, expected) = KNOWN.checks[3];
        assert_eq!(853776, at);
        assert_eq!(h("8B442404 8B4918 69C0EC000000"), h(expected)[..13]);
        let (at, expected) = KNOWN.checks[4];
        assert_eq!(853936, at);
        assert_eq!(h("6AFF 68 396EC500"), expect(expected, IMAGE));
    }

    #[test]
    fn on_the_expected_bytes_the_routines_are_written_first_and_then_the_sites() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![
                    PAGE,
                    image + KNOWN.place,
                    image + KNOWN.slot,
                    image + 853776,
                    image + 853936
                ],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert!(!game.last_writable);
            assert_eq!(routines(image, PAGE), game.writes[0].1);
            let place = h(&format!("E9{}", le(PAGE.wrapping_sub(image + 852709))));
            assert_eq!(place, game.writes[1].1);
            let slot = h(&format!(
                "E9{}90",
                le((PAGE + 35).wrapping_sub(image + 853315))
            ));
            assert_eq!(slot, game.writes[2].1);
            let set = h(&format!(
                "E9{}9090",
                le((PAGE + 64).wrapping_sub(image + 853781))
            ));
            assert_eq!(set, game.writes[3].1);
            let get = h(&format!(
                "E9{}9090",
                le((PAGE + 101).wrapping_sub(image + 853941))
            ));
            assert_eq!(get, game.writes[4].1);
            for (i, b) in before.iter().enumerate() {
                let i32 = i as u32;
                if !(KNOWN.place..KNOWN.place + 5).contains(&i32)
                    && !(KNOWN.slot..KNOWN.slot + 6).contains(&i32)
                    && !(853776..853783).contains(&i32)
                    && !(853936..853943).contains(&i32)
                {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for n in 1..=KNOWN.checks.len() {
            let (at, expected) = KNOWN.checks[n - 1];
            for changed in [at, at + expect(expected, IMAGE).len() as u32 - 1] {
                let mut game = game(IMAGE);
                game.memory[changed as usize] = game.memory[changed as usize].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1;
        for (game, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routines could not be written"),
            (
                &mut no_jump,
                "a jump to the routines could not be written; 0 of 4 places are guarded",
            ),
        ] {
            let site = game.at(IMAGE + KNOWN.place, 5);
            assert_eq!(Err(why.to_string()), KNOWN.apply(game));
            assert_eq!(site, game.at(IMAGE + KNOWN.place, 5));
        }
    }

    #[test]
    fn a_later_failed_write_says_how_many_places_are_guarded() {
        // the first write is the routines'
        for guarded in 1..4_usize {
            let mut game = game(IMAGE);
            game.writes_allowed = guarded + 1;
            let sites = [
                (KNOWN.place, 5),
                (KNOWN.slot, 6),
                (KNOWN.set, 7),
                (KNOWN.get, 7),
            ];
            let before = sites.map(|(at, len)| game.at(IMAGE + at, len));
            assert_eq!(
                Err(format!(
                    "a jump to the routines could not be written; {guarded} of 4 places are guarded"
                )),
                KNOWN.apply(&mut game)
            );
            for (i, (at, len)) in sites.into_iter().enumerate() {
                assert_eq!(i >= guarded, before[i] == game.at(IMAGE + at, len));
            }
        }
    }
}
