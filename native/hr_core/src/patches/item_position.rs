use crate::game::{Game, Outcome, check_all, h, rel};

/// A multiplayer game names another player's item by its position in the copy of his item list. A player whose game did not announce items he added (see `box_announce`) sends positions past the end of that copy, and two places of the game use them unchecked:
/// placing the item in the world writes past the end and then reads address 0, and a slot change writes past the end.
/// Each is pointed at a routine in a page of the game's memory that leaves such a position out: the item is not placed, or that one change is skipped; positions inside the list go the game's way. (The third place, the weapon's name in the shot line, is part of `shot_weapon_name`.)
/// The routines keep the registers and the stack the game relies on; every place is checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct ItemPosition {
    pub place: u32,
    pub place_back: u32,
    pub slot: u32,
    pub slot_back: u32,
    /// Where the slot change's loop goes on with the next change.
    pub slot_next: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl ItemPosition {
    pub const KNOWN: Self = Self {
        place: 852704,
        place_back: 852709,
        slot: 853310,
        slot_back: 853316,
        slot_next: 853339,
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
        ],
    };

    /// The size of the two routines: the placing's, then the slot change's.
    pub const SIZE: usize = Self::PLACE + Self::SLOT;
    const PLACE: usize = 35;
    const SLOT: usize = 29;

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
        c
    }

    /// Checks every place, then writes the routines and points both sites at them; nothing is written unless every check passed.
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
        for (site, to, len) in [
            (self.place, page, self.place_back - self.place),
            (
                self.slot,
                page.wrapping_add(Self::PLACE as u32),
                self.slot_back - self.slot,
            ),
        ] {
            let site = image.wrapping_add(site);
            let mut bytes = vec![0xE9];
            bytes.extend(rel(site, 5, to));
            bytes.resize(len as usize, 0x90);
            if !game.write(site, &bytes) {
                return Err("a jump to the routines could not be written".into());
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
    use iced_x86::{Decoder, DecoderOptions};

    const KNOWN: ItemPosition = ItemPosition::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 1_000_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    /// Runs one routine with the list `count` records long for `position`: the address it leaves for, or 0 for the early return. Only the instructions the routines hold are stepped.
    fn run(image: u32, page: u32, start: usize, position: u32, count: u32) -> (u32, u32) {
        use iced_x86::{Mnemonic, OpKind, Register};
        const RECORD: u32 = 0xEC;
        let code = KNOWN.code(image, page);
        let mut decoder =
            Decoder::with_ip(32, &code, page as u64, DecoderOptions::NONE);
        let (mut eax, mut ecx, mut edx, mut edi) = (0u32, 0u32, 7u32, 0u32);
        // the placing: `ecx` the list, its argument on the stack; the slot change: `ecx` the position
        if start != 0 {
            ecx = position;
        }
        let (mut overflow, mut below) = (false, false);
        let mut at = start;
        loop {
            decoder.set_position(at).unwrap();
            decoder.set_ip(page as u64 + at as u64);
            let i = decoder.decode();
            at += i.len();
            let target = || i.near_branch_target() as u32;
            let go = |at: &mut usize| *at = (target() - page) as usize;
            match i.mnemonic() {
                Mnemonic::Mov => match (i.op0_register(), i.op1_kind()) {
                    (Register::EAX, OpKind::Memory) => eax = position,
                    // the list's bounds: the difference is what counts
                    (Register::EDX, OpKind::Memory) => edx = count * RECORD,
                    (Register::EDI, OpKind::Memory) => edi = count * RECORD,
                    _ => panic!("{i}"),
                },
                Mnemonic::Sub => {}
                Mnemonic::Imul => {
                    let v = if i.op0_register() == Register::EAX {
                        &mut eax
                    } else {
                        &mut ecx
                    };
                    let (product, o) = (*v as i32).overflowing_mul(RECORD as i32);
                    *v = product as u32;
                    overflow = o;
                }
                Mnemonic::Cmp => {
                    below = if i.op0_register() == Register::EAX {
                        eax < edx
                    } else {
                        ecx < edi
                    }
                }
                Mnemonic::Jo if overflow => go(&mut at),
                Mnemonic::Jo => {}
                Mnemonic::Jae if !below => go(&mut at),
                Mnemonic::Jae => {}
                Mnemonic::Push => {}
                Mnemonic::Inc => edx += 1,
                Mnemonic::Jmp => return (target() - image, edx),
                Mnemonic::Ret => {
                    assert_eq!(0x18, i.immediate16());
                    return (0, edx);
                }
                _ => panic!("{i}"),
            }
        }
    }

    #[test]
    fn a_position_inside_the_list_goes_on_and_one_past_the_end_is_left_out() {
        // the last position, one past it, far past it, a negative one and one whose offset overflows
        let count = 20;
        for (position, inside) in [
            (0, true),
            (19, true),
            (20, false),
            (498, false),
            (u32::MAX, false),
            (0x0100_0000, false),
        ] {
            for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
                let (to, _) = run(image, page, 0, position, count);
                assert_eq!(if inside { KNOWN.place_back } else { 0 }, to, "{position}");
                let (to, done) = run(image, page, ItemPosition::PLACE, position, count);
                if inside {
                    assert_eq!((KNOWN.slot_back, 7), (to, done), "{position}");
                } else {
                    assert_eq!((KNOWN.slot_next, 8), (to, done), "{position}");
                }
            }
        }
        assert_eq!(0, run(IMAGE, PAGE, 0, 0, 0).0);
    }

    #[test]
    fn the_routines_replay_the_replaced_instructions_and_go_back_behind_the_sites() {
        let (_, expected) = KNOWN.checks[0];
        let code = KNOWN.code(IMAGE, PAGE);
        // the replaced instructions of the placing are run again on the way back
        let replaced = &h(expected)[..5];
        assert_eq!(replaced, &code[22..27]);
        assert_eq!(KNOWN.place + 5, KNOWN.place_back);
        // the slot change: the replaced multiply is run, then on behind it
        let (at, expected) = KNOWN.checks[2];
        let loop_bytes = h(expected);
        let site = (KNOWN.slot - at) as usize;
        assert_eq!(h("69C9EC000000"), loop_bytes[site..site + 6]);
        assert_eq!(KNOWN.slot + 6, KNOWN.slot_back);
        // the next change starts with the loop's end test
        let next = (KNOWN.slot_next - at) as usize;
        assert_eq!(h("8B4854 2B4850"), loop_bytes[next..next + 6]);
    }

    #[test]
    fn on_the_expected_bytes_the_routines_are_written_first_and_then_both_sites() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + KNOWN.place, image + KNOWN.slot],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert!(!game.last_writable);
            assert_eq!(KNOWN.code(image, PAGE), game.writes[0].1);
            for (write, site, to, len) in [
                (1, KNOWN.place, PAGE, 5),
                (2, KNOWN.slot, PAGE + ItemPosition::PLACE as u32, 6),
            ] {
                let mut jump = vec![0xE9];
                jump.extend(rel(image + site, 5, to));
                jump.resize(len, 0x90);
                assert_eq!(jump, game.writes[write].1);
            }
            for (i, b) in before.iter().enumerate() {
                let i32 = i as u32;
                if !(KNOWN.place..KNOWN.place + 5).contains(&i32)
                    && !(KNOWN.slot..KNOWN.slot + 6).contains(&i32)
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
            (&mut no_jump, "a jump to the routines could not be written"),
        ] {
            let site = game.at(IMAGE + KNOWN.place, 5);
            assert_eq!(Err(why.to_string()), KNOWN.apply(game));
            assert_eq!(site, game.at(IMAGE + KNOWN.place, 5));
        }
    }
}
