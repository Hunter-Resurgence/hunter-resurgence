use crate::game::{Game, Outcome, check_all, d, h, rel};

/// Picking up a placed object (a tree stand, a blind, a decoy) takes what the player holds out of the hand at once, also while the character is using it
/// (a call being sounded, binoculars or camera raised). Only the item in the hand can end that pose, so from then on no item comes to the hand until a fast travel.
/// The routine asks the game whether the item in the hand can be put away at that moment. If it can't, it stays in the hand, and the game's own switch,
/// which is noted either way, puts it away as soon as the character is free. In every other case the game does what it did before.
/// Nothing is written unless every checked place holds the known values.
/// A guest gets there with one ordinary click while he holds a call: the pick-up waits for the host's answer, and the same click still sounds the call.
/// Binoculars and a camera are raised and lowered by a press each, so they stay up until the player presses once more. Not covered: placing an object while another item is in use; if the inventory is refreshed meanwhile,
/// the game forgets the noted switch and the object waits in its slot until its key is pressed. Every placed object is picked up through this one place; a tower takes nothing out of the hand.
pub struct StandPickup {
    /// Offset from the image base of the 6 bytes replaced by a jump to the routine: the test for an empty slot and the load of the item's methods.
    pub site: u32,
    /// Where the game goes on when the slot is empty: past putting the item away (the target of the replaced jump).
    pub skip: u32,
    /// The game's test whether a character's pose takes an event now; it changes nothing.
    pub test: u32,
    /// The event "put the item away".
    pub event: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl StandPickup {
    pub const KNOWN: Self = Self {
        site: 916881,
        skip: 916913,
        test: 3430832,
        event: 14401248,
        checks: &[
            // the whole function that puts the item away when an object is picked up
            (
                916848,
                "8B477C 8B8898000000 8B442404 E83EB63100 83F8FF 742B 83F817 7426 56 8B74C140 85F6 741C 8B16 8B82D4000000 6A03 8BCE FFD0 \
                 8B16 8B8204010000 6A00 8BCE FFD0 5E 8B477C 8B8890000000 8B915C030000 8B442408 898250010000 C20800",
            ),
            // the whole test the routine calls
            (
                3430832,
                "8B87C0030000 53 32DB 55 8B6C240C 3BC8 7419 8B87CC030000 8B0CC8 85C9 743A 8B11 8B02 55 FFD0 5D 5B C20400 56 33F6 85C0 7E1F \
                 8B8FCC030000 8B0CF1 85C9 7409 8B11 8B02 55 FFD0 0AD8 46 3BB7C0030000 7CE1 5E 5D 8AC3 5B C20400 5D 8AC3 5B C20400",
            ),
            // the game's own "put the item away": the upper body (entry 1 of the list of rules) is asked for the same event
            (
                3110752,
                "8B86CC030000 8B4008 8B10 8BC8 8B4204 68 @14401248 FFD0",
            ),
        ],
    };

    pub const SIZE: usize = 55;

    /// The routine for an image loaded at `image`, written at `page`. In the game's function `esi` is the item of the current slot and `edi` the picked-up object.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let to = |at: u32, len: u32, target: u32| {
            rel(page.wrapping_add(at), len, image.wrapping_add(target))
        };
        [
            // test esi, esi; je out
            &h("85F6 742E")[..],
            // cmp byte [esi+198], 0 (not in the hand: as before); je orig
            &h("80BEC600000000 741E"),
            // push edi; edi = the object's item's owner; ecx = 1 (upper body); push the event
            &h("57 8B477C 8BB890000000 B901000000 68"),
            &d(image.wrapping_add(self.event)),
            // call the test (it removes its argument); pop edi; test al, al; je out
            &h("E8"),
            &to(33, 5, self.test),
            &h("5F 84C0 7407"),
            // orig: mov edx, [esi]; jmp back behind the replaced bytes
            &h("8B16 E9"),
            &to(45, 5, self.site.wrapping_add(6)),
            // out: jmp past putting the item away
            &h("E9"),
            &to(50, 5, self.skip),
        ]
        .concat()
    }

    /// Checks every place, then writes the routine and points the site at it.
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
            return Err("the routine could not be written".into());
        }
        let site = image.wrapping_add(self.site);
        // a jump to the routine, then one filler byte
        let jump = [&h("E9")[..], &rel(site, 5, page), &h("90")].concat();
        if game.write(site, &jump) {
            Ok(())
        } else {
            Err("the jump to the routine could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use crate::patches::log_lock::tests::decodes;

    /// The image holds the checked places and nothing else.
    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 3_500_000];
        for (at, expected) in StandPickup::KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..][..e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    /// `target - next` as the 4 bytes of a jump or call whose next instruction is at `next`.
    fn distance(next: u32, target: u32) -> Vec<u8> {
        target.wrapping_sub(next).to_le_bytes().to_vec()
    }

    #[test]
    fn the_six_bytes_become_a_jump_to_the_routine_and_nothing_else_changes() {
        // the page above the image, then below it
        for image in [IMAGE, 1073741824] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), StandPickup::KNOWN.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + 916881],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(StandPickup::SIZE, game.allocated);
            assert_eq!(StandPickup::KNOWN.code(image, PAGE), game.writes[0].1);
            let jump = [h("E9"), distance(image + 916886, PAGE), h("90")].concat();
            assert_eq!(jump, game.at(image + 916881, 6));
            assert_eq!(before[..916881], game.memory[..916881]);
            assert_eq!(before[916887..], game.memory[916887..]);
        }
    }

    #[test]
    fn the_routine_is_these_bytes() {
        for (image, page) in [(4194304u32, 67108864u32), (1073741824, 2097152)] {
            let expected = [
                h("85F6 742E 80BEC600000000 741E 57 8B477C 8BB890000000 B901000000 68"),
                (image + 14401248).to_le_bytes().to_vec(),
                h("E8"),
                distance(page + 38, image + 3430832),
                h("5F 84C0 7407 8B16 E9"),
                distance(page + 50, image + 916887),
                h("E9"),
                distance(page + 55, image + 916913),
            ]
            .concat();
            let code = StandPickup::KNOWN.code(image, page);
            assert_eq!(expected, code);
            assert_eq!(StandPickup::SIZE, code.len());
            decodes(&code, page);
        }
    }

    #[test]
    fn the_branches_go_to_the_load_and_to_the_way_out_and_back_to_the_games_own_places() {
        use iced_x86::{Decoder, DecoderOptions, Mnemonic};
        let (image, page) = (4194304u32, 67108864u32);
        let code = StandPickup::KNOWN.code(image, page);
        let decoder = Decoder::with_ip(32, &code, page.into(), DecoderOptions::NONE);
        let targets: Vec<(Mnemonic, u64)> = decoder
            .into_iter()
            .filter(|i| matches!(i.mnemonic(), Mnemonic::Je | Mnemonic::Jmp | Mnemonic::Call))
            .map(|i| (i.mnemonic(), i.near_branch_target()))
            .collect();
        let (orig, out) = (u64::from(page) + 43, u64::from(page) + 50);
        // where the replaced jump of the game went: 2 bytes into the site, 2 long, 28 forward
        let games_skip = u64::from(image) + 916881 + 4 + 28;
        assert_eq!(
            vec![
                (Mnemonic::Je, out),
                (Mnemonic::Je, orig),
                (Mnemonic::Call, u64::from(image) + 3430832),
                (Mnemonic::Je, out),
                (Mnemonic::Jmp, u64::from(image) + 916887),
                (Mnemonic::Jmp, games_skip),
            ],
            targets
        );
    }

    #[test]
    fn any_other_value_in_a_checked_byte_writes_nothing() {
        let mut game = game(IMAGE);
        for (i, (at, expected)) in StandPickup::KNOWN.checks.iter().enumerate() {
            let at = *at as usize;
            for byte in at..at + expect(expected, IMAGE).len() {
                game.memory[byte] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", i + 1)),
                    StandPickup::KNOWN.apply(&mut game),
                    "byte {byte}"
                );
                game.memory[byte] ^= 1;
            }
        }
        assert!(game.writes.is_empty());
        assert_eq!(0, game.allocated);
    }

    #[test]
    fn an_unreadable_game_no_memory_or_a_failed_write_is_reported() {
        let unreadable = FakeGame::new(0, vec![0; 16]);
        let too_short = FakeGame::new(IMAGE, vec![0; 16]);
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1;
        for (mut game, why, written) in [
            (unreadable, "the game's memory could not be read", 0),
            (too_short, "check 1 could not be read", 0),
            (no_page, "no memory could be allocated in the game", 0),
            (no_routine, "the routine could not be written", 0),
            (no_jump, "the jump to the routine could not be written", 1),
        ] {
            let before = game.memory.clone();
            assert_eq!(Err(why.into()), StandPickup::KNOWN.apply(&mut game));
            assert_eq!(written, game.writes.len());
            assert_eq!(before, game.memory);
        }
    }
}
