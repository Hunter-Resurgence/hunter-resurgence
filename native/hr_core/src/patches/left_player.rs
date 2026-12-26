use crate::game::{Game, Outcome, check_all, d, h, rel};

/// A player who leaves a hunt is taken off the player list, but his figure was only removed with his player object, and every dead animal he shared the hunt with, of those the other PC runs itself, holds that object until it is harvested or despawns: he stayed standing on that PC.
/// Just after the game has marked him as leaving, one instruction is replaced by a jump to a routine that switches his character off with the game's own call for a player who is far away, which hides his body and the items he wears or holds (hiding alone would not do: the figure is animated apart from the player list, so a change of weapon under way would finish and show the weapon again, and a switched-off character gets no animation updates), has the game put away what he wields (only that hides the ammunition on a weapon and in a quiver), and does the replaced instruction. The mark itself stays where it is: the lost page fix checks it. Nothing is freed: his player, character and items stay in memory until the game drops the player object. Things he placed in the world are untouched.
/// Every checked place must match before anything is written; on any other exe or any other value nothing is written.
/// It changes only what this PC shows, so each player needs it.
#[derive(Debug, Clone, Copy)]
pub struct LeftPlayer {
    pub site: u32,
    /// The game's "put away everything wielded" (the inventory and whether at once, both on the stack).
    pub unwield: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl LeftPlayer {
    pub const KNOWN: Self = Self {
        site: 3361915,
        unwield: 4165520,
        checks: &[
            // the leaving player, taken from the list after the game marked him
            (3361909, "8B 75 58 8B 04 3E"),
            // the replaced instruction and what follows it, which sets the flags anew
            (3361915, "0F BE 80 6A 1A 00 00"),
            (3361922, "03 F7 83 F8 FF"),
            // the test for an initialised inventory
            (1932550, "8A 83 69 1A 00 00"),
            // how the game switches a far player's character off
            (
                1933480,
                "8B 8F F4 15 00 00 8B 81 B4 00 00 00 8B 50 10 81 C1 B4 00 00 00 FF D2",
            ),
            // the player's spawned flag, the character's switched-on bit
            (1933606, "C6 87 80 1B 00 00 00"),
            (
                1933618,
                "8B 87 F4 15 00 00 8B 88 E4 03 00 00 D1 E9 F6 C1 01",
            ),
            // where the inventory is, and the game's own call that puts everything away
            (
                854382,
                "8B 8F F4 15 00 00 8B B1 44 04 00 00 85 F6 74 1A 6A 01 56 E8 0A 86 32 00",
            ),
            // its start and its return, which takes both arguments off the stack
            (4165520, "55 8B 6C 24 08 56 57 33 C0 8D 4D 40"),
            (4165693, "C2 08 00"),
        ],
    };

    /// The replaced instruction: the player's group, read from him (`eax`).
    const REPLACED: &'static str = "0F BE 80 6A 1A 00 00";
    /// The routine's size.
    pub const SIZE: usize = 89;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // all registers kept; edi = the player, esi = his character, without one there is nothing to hide
        c.extend(h("60 8BF8 8BB7F4150000 85F6 743F"));
        // spawned, or switched on all the same; else only what he wields is left to put away: a change of weapon shows it even when he is off
        c.extend(h("80BF801B000000 7509 F686E403000002 7412"));
        // the character off; no longer spawned
        c.extend(h("8D8EB4000000 8B01 FF5010 C687801B000000"));
        // an initialised inventory: everything wielded put away, at once
        c.extend(h("8B8644040000 85C0 7411 80BF691A000000 7408 6A01 50 E8"));
        let next = page.wrapping_add(c.len() as u32 + 4);
        c.extend(d(image.wrapping_add(self.unwield).wrapping_sub(next)));
        // registers back, the replaced instruction, then the game after it
        c.extend(h("61"));
        c.extend(h(Self::REPLACED));
        c.extend(h("E9"));
        let next = page.wrapping_add(c.len() as u32 + 4);
        let back = image.wrapping_add(self.site + h(Self::REPLACED).len() as u32);
        c.extend(d(back.wrapping_sub(next)));
        c
    }

    /// Checks every place, then writes the routine and the jump to it; nothing is written unless every check passed.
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
        // a jump to the routine, then two filler bytes
        let mut jump = h("E9");
        jump.extend(rel(site, 5, page));
        jump.extend(h("9090"));
        if !game.write(site, &jump) {
            return Err("the jump to the routine could not be written".into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;

    const SIZE_OF_IMAGE: usize = 4_200_000;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; SIZE_OF_IMAGE];
        for (at, expected) in LeftPlayer::KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..][..e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_instruction_becomes_a_jump_to_the_routine_and_nothing_else_changes() {
        for image in [IMAGE, 0x4000_0000] {
            let mut game = game(image);
            assert_eq!(Ok(()), LeftPlayer::KNOWN.apply(&mut game));
            assert_eq!(LeftPlayer::SIZE, game.allocated);
            assert_eq!(2, game.writes.len());
            assert_eq!(PAGE, game.writes[0].0);
            assert_eq!(LeftPlayer::KNOWN.code(image, PAGE), game.writes[0].1);
            let mut jump = h("E9");
            jump.extend(d(PAGE.wrapping_sub(image + 3361915 + 5)));
            jump.extend(h("9090"));
            assert_eq!((image + 3361915, jump), game.writes[1].clone());
        }
    }

    #[test]
    fn the_routine_hides_does_the_replaced_instruction_and_goes_back() {
        for (image, page) in [(IMAGE, PAGE), (0x4000_0000, 0x0020_0000)] {
            let expected = [
                h("60 8B F8 8B B7 F4 15 00 00 85 F6 74 3F"),
                h("80 BF 80 1B 00 00 00 75 09 F6 86 E4 03 00 00 02 74 12"),
                h("8D 8E B4 00 00 00 8B 01 FF 50 10"),
                h("C6 87 80 1B 00 00 00"),
                h("8B 86 44 04 00 00 85 C0 74 11 80 BF 69 1A 00 00 00 74 08 6A 01 50 E8"),
                d((image + 4165520).wrapping_sub(page + 76)).to_vec(),
                h("61 0F BE 80 6A 1A 00 00 E9"),
                d((image + 3361922).wrapping_sub(page + 89)).to_vec(),
            ]
            .concat();
            assert_eq!(expected, LeftPlayer::KNOWN.code(image, page));
            assert_eq!(LeftPlayer::SIZE, expected.len());
        }
    }

    #[test]
    fn every_branch_lands_on_the_start_of_its_step() {
        let code = LeftPlayer::KNOWN.code(IMAGE, PAGE);
        // (where the short branch is, where it must land, the step's first bytes there)
        for (from, to, step) in [
            (11, 76, "61 0F BE"),
            (20, 31, "8D 8E B4 00 00 00"),
            (29, 49, "8B 86 44 04 00 00"),
            (57, 76, "61 0F BE"),
            (66, 76, "61 0F BE"),
        ] {
            assert!([0x74, 0x75].contains(&code[from]), "no branch at {from}");
            assert_eq!(to, from + 2 + code[from + 1] as usize, "branch at {from}");
            assert_eq!(h(step), code[to..to + h(step).len()], "branch at {from}");
        }
    }

    #[test]
    fn the_replaced_instruction_and_the_call_are_the_ones_checked() {
        let known = LeftPlayer::KNOWN;
        assert_eq!((known.site, LeftPlayer::REPLACED), known.checks[1]);
        assert_eq!(known.unwield, known.checks[8].0);
        // the game's own call, at the end of the checked bytes, goes to the same place
        let (at, expected) = known.checks[7];
        let call = expect(expected, IMAGE);
        let n = call.len();
        let displacement = u32::from_le_bytes(call[n - 4..].try_into().unwrap());
        assert_eq!(known.unwield, (at + n as u32).wrapping_add(displacement));
    }

    #[test]
    fn the_player_hidden_is_the_one_just_taken_from_the_list() {
        use iced_x86::{Decoder, DecoderOptions, Mnemonic, Register};
        let known = LeftPlayer::KNOWN;
        // the first checked place ends at the replaced instruction, and its last instruction loads the player
        let (at, expected) = known.checks[0];
        let taken = expect(expected, IMAGE);
        assert_eq!(known.site, at + taken.len() as u32);
        let load = Decoder::new(32, &taken, DecoderOptions::NONE)
            .into_iter()
            .last()
            .unwrap();
        // the routine takes that register as the player, after the save of the registers
        let code = known.code(IMAGE, PAGE);
        let player = Decoder::new(32, &code[1..], DecoderOptions::NONE).decode();
        assert_eq!(
            (Mnemonic::Mov, Mnemonic::Mov),
            (load.mnemonic(), player.mnemonic())
        );
        assert_eq!(load.op0_register(), player.op1_register());
        assert_eq!(Register::EDI, player.op0_register());
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        for (n, (at, expected)) in LeftPlayer::KNOWN.checks.iter().enumerate() {
            for byte in 0..expect(expected, IMAGE).len() {
                let mut game = game(IMAGE);
                game.memory[*at as usize + byte] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    LeftPlayer::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn another_exe_no_memory_and_failed_writes_are_reported() {
        let mut other = FakeGame::new(IMAGE, vec![0; SIZE_OF_IMAGE]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            LeftPlayer::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1;
        for (game, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut no_jump, "the jump to the routine could not be written"),
        ] {
            assert_eq!(Err(why.to_string()), LeftPlayer::KNOWN.apply(game));
            assert_eq!(
                h(LeftPlayer::REPLACED),
                game.at(IMAGE + 3361915, 7),
                "{why}"
            );
        }
    }
}
