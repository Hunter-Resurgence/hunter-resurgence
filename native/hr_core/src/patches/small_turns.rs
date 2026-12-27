use crate::game::{Game, Outcome, check_all, expect};

/// While the player walks, the whole body takes each frame's sideways turn, and the turn is then taken off the view. The game works out how far to turn the body with too few digits: a turn below about 0.04 to 0.08 degrees, depending on the direction faced, comes out as none.
/// It was taken off the view all the same, so slow aiming while walking stood still or went in jumps.
/// The test before the body is turned asks "more than nothing" today; it now asks for more than 1/640 rad (0.09 degrees), above every turn the body can lose. A smaller turn stays in the view, where the player sees it at once, until it adds up to one the body takes.
/// The look code is checked around the replaced bytes and at the value compared with before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct SmallTurns {
    pub site: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl SmallTurns {
    pub const KNOWN: Self = Self {
        site: 3158114,
        checks: &[
            // the part of the turn beyond the range in which only the upper body turns, and how much of it this frame's turning speed allows
            (
                3157925,
                "F3 0F 10 43 28 83 F8 02 0F 94 44 24 0F 0F 2F 05 @10755664 72 05 0F 28 CA EB 08 8B 45 14 F3 0F 10 48 04 F3 0F 10 83 78 01 00 00 0F 2F D0 76 0A F3 0F 10 25 @10731620 EB 08 F3 0F 10 25 @10666088 0F 57 C7 0F 2F D0 F3 0F 11 64 24 10 76 03 0F 57 C7 8B 0D @16311888 80 79 08 00 F3 0F 5C C1 F3 0F 11 44 24 14 74 0A F3 0F 10 0D @10402744 EB 05 F3 0F 10 49 18 F3 0F 59 0D @12850700 0F 2E C2 9F F3 0F 11 4C 24 18 F6 C4 44 0F 8B 9C 00 00 00 80 79 08 00 8B 45 14 F3 0F 10 58 10 F3 0F 59 D8 F3 0F 58 58 0C 74 0A F3 0F 10 0D @10402744 EB 05 F3 0F 10 49 18 F3 0F 59 CB",
            ),
            // the replaced bytes: the smaller of the two, compared with nothing
            (3158114, "0F 2F C8 76 03 0F 28 C8 0F 2F CA"),
            // the jump past the turn, and the call that turns the body and takes the turn off the view
            (
                3158125,
                "76 4C 80 3D @12830086 00 6A 00 8B FB 51 74 12 8B 55 08 F3 0F 59 CC F3 0F 11 0C 24 8B CE 51 52 EB 10 8B 4D 08 F3 0F 59 C4 F3 0F 11 04 24 8B C6 50 51 E8 3C 45 00 00",
            ),
            // the game's own constant 1/640, which the new bytes compare with
            (11103576, "CD CC CC 3A"),
        ],
    };

    /// The bytes written at the site, as many as were there: the smaller of the two in one instruction, compared with the constant.
    pub const PATCH: &str = "F3 0F 5D C8 0F 2F 0D @11103576";

    /// Checks every place, then writes the site in one write; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        if game.write(image.wrapping_add(self.site), &expect(Self::PATCH, image)) {
            Ok(())
        } else {
            Err("the new bytes could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use iced_x86::{Decoder, DecoderOptions, Mnemonic, Register};

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 11_200_000];
        for (at, expected) in SmallTurns::KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..][..e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_new_bytes_replace_the_site_in_one_write_and_nothing_else() {
        for (image, bytes) in [
            (IMAGE, "F3 0F 5D C8 0F 2F 0D 58 6D E9 00"),
            (134217728, "F3 0F 5D C8 0F 2F 0D 58 6D A9 08"),
        ] {
            let mut game = game(image);
            let mut wanted = game.memory.clone();
            assert_eq!(Ok(()), SmallTurns::KNOWN.apply(&mut game));
            let bytes = crate::game::h(bytes);
            wanted[3158114..][..bytes.len()].copy_from_slice(&bytes);
            assert_eq!(vec![(image + 3158114, bytes)], game.writes);
            assert_eq!(0, game.allocated);
            assert!(wanted == game.memory);
        }
    }

    #[test]
    fn a_turn_up_to_the_constant_jumps_past_the_body_s_turn_and_a_larger_one_reaches_it() {
        let mut game = game(IMAGE);
        assert_eq!(Ok(()), SmallTurns::KNOWN.apply(&mut game));
        let code = &game.memory[3158114..3158180];
        let mut decoder = Decoder::with_ip(32, code, 3158114, DecoderOptions::NONE);
        let smaller = decoder.decode();
        assert_eq!(Mnemonic::Minss, smaller.mnemonic());
        assert_eq!(
            (Register::XMM1, Register::XMM0),
            (smaller.op0_register(), smaller.op1_register())
        );
        let compare = decoder.decode();
        assert_eq!(Mnemonic::Comiss, compare.mnemonic());
        assert_eq!(Register::XMM1, compare.op0_register());
        let constant = (compare.memory_displacement32() - IMAGE) as usize;
        let value = f32::from_le_bytes(game.memory[constant..][..4].try_into().unwrap());
        // above the largest turn the body can lose (0.0782 degrees), and not more than a tenth of a degree
        assert!((0.0782..0.1).contains(&value.to_degrees()), "{value}");
        // the game's own jump follows: at or below the constant past the call, which ends at 3158180
        let skip = decoder.decode();
        assert_eq!((3158125, Mnemonic::Jbe), (skip.ip(), skip.mnemonic()));
        assert_eq!(3158203, skip.near_branch_target());
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        let mut game = game(IMAGE);
        for (n, (at, expected)) in SmallTurns::KNOWN.checks.iter().enumerate() {
            for k in 0..expect(expected, IMAGE).len() {
                game.memory[*at as usize + k] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    SmallTurns::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                game.memory[*at as usize + k] ^= 1;
            }
        }
    }

    #[test]
    fn another_exe_an_unreadable_image_and_a_failed_write_are_reported() {
        let mut other = FakeGame::new(IMAGE, vec![0; 11_200_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            SmallTurns::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            SmallTurns::KNOWN.apply(&mut unknown)
        );
        let mut no_write = game(IMAGE);
        no_write.writes_allowed = 0;
        assert_eq!(
            Err("the new bytes could not be written".into()),
            SmallTurns::KNOWN.apply(&mut no_write)
        );
    }
}
