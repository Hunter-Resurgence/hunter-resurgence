use crate::game::{Game, Outcome, check_all, expect};

/// While the player walks, the whole body takes each frame's sideways turn, and the turn is then taken off the view. The game works out how far to turn the body with too few digits: a turn below about 0.04 to 0.08 degrees, depending on the direction faced, comes out as none.
/// It was taken off the view all the same, so slow aiming while walking stood still or went in jumps.
/// A turn up to 1/640 rad (0.09 degrees, above every turn the body can lose) now either stays in the view, where the player sees it at once, or turns the body by 1/640 rad, which leaves the difference in the view. What the player sees is right in both cases.
/// Which of the two depends on the side: the rest left in the view is never below zero, because the game sends the angle between body and view to the other players rounded down to steps of 2.9 degrees, and the smallest rest below zero would show them the hunter's upper body turned aside.
/// Above about 335 frames a second a prone hunter's turning speed allows less than 1/640 rad a frame. His body then turns by 1/640 rad all the same, so a little faster than before; a smaller turn would be lost.
/// Where the game allows no turn at all, as for a prone hunter who aims, there is none, with the game's smoothing switched on or off.
/// The look code is checked around and in the replaced bytes and at the value compared with before anything is written; on any other exe or any other value nothing is written.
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
            // the replaced bytes: the smaller of the two, or the whole part with the game's smoothing switched off, turns the body when it is more than nothing
            (
                3158114,
                "0F 2F C8 76 03 0F 28 C8 0F 2F CA 76 4C 80 3D @12830086 00 6A 00 8B FB 51 74 12 8B 55 08 F3 0F 59 CC F3 0F 11 0C 24 8B CE 51 52 EB 10 8B 4D 08 F3 0F 59 C4 F3 0F 11 04 24 8B C6 50 51 E8 3C 45 00 00",
            ),
            // what follows the turn, and at 3158203 what follows without one
            (
                3158180,
                "F3 0F 10 3D @11006288 0F 57 D2 F3 0F 10 64 24 10 F3 0F 10 44 24 14 0F 2F 44 24 18 72 12 F3 0F 59 25 @10348972 8B D6 F3 0F 11 A2 5C 07 00 00",
            ),
            // the game's own constant 1/640
            (11103576, "CD CC CC 3A"),
        ],
    };

    /// The bytes written at the site, as many as were there.
    pub const PATCH: &str = concat!(
        // the smaller of the two is nothing: no turn, as before
        "F3 0F 5D C8 0F 2F CA 76 50 ",
        // the whole part with the game's smoothing switched off
        "80 3D @12830086 00 75 03 0F 28 C8 ",
        // at least 1/640
        "F3 0F 5F 0D @11103576 ",
        // on the side above zero, a part below that is left in the view
        "0F 2F D4 77 05 0F 2F C1 72 32 ",
        // the call that turns the body, with the same arguments as before, and a filler
        "F3 0F 59 CC 6A 00 89 DF 51 F3 0F 11 0C 24 56 FF 75 08 E8 40 45 00 00 0F 1F 40 00",
    );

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
    use iced_x86::{Decoder, DecoderOptions, Mnemonic, OpKind, Register};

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
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let mut wanted = game.memory.clone();
            assert_eq!(Ok(()), SmallTurns::KNOWN.apply(&mut game));
            let bytes = expect(SmallTurns::PATCH, image);
            assert_eq!(66, bytes.len());
            // the smoothing switch and the constant, wherever the image lies
            assert_eq!((image + 12830086).to_le_bytes(), bytes[11..15]);
            assert_eq!((image + 11103576).to_le_bytes(), bytes[25..29]);
            wanted[3158114..][..66].copy_from_slice(&bytes);
            assert_eq!(vec![(image + 3158114, bytes)], game.writes);
            assert_eq!(0, game.allocated);
            assert!(wanted == game.memory);
        }
    }

    /// Runs the new bytes for a turn of `part` beyond the body's range on the side `side` (1 or -1), of which this frame's speed allows `allowed`: the angle the body is turned by, or none.
    fn turned(allowed: f32, part: f32, side: f32, smoothing: bool) -> Option<f32> {
        let mut game = game(IMAGE);
        assert_eq!(Ok(()), SmallTurns::KNOWN.apply(&mut game));
        let float = |at: u32| {
            let at = (at - IMAGE) as usize;
            f32::from_le_bytes(game.memory[at..at + 4].try_into().unwrap())
        };
        let mut xmm = [part, allowed, 0.0, f32::NAN, side];
        let index = |r: Register| r as usize - Register::XMM0 as usize;
        let (mut equal, mut above, mut below) = (false, false, false);
        let mut stack = Vec::new();
        let mut at = 3158114u64;
        loop {
            let code = &game.memory[at as usize..][..16];
            let i = Decoder::with_ip(32, code, at, DecoderOptions::NONE).decode();
            at = i.next_ip();
            let source = |xmm: &[f32; 5]| match i.op1_kind() {
                OpKind::Register => xmm[index(i.op1_register())],
                _ => float(i.memory_displacement32()),
            };
            let jump = match i.mnemonic() {
                Mnemonic::Minss => {
                    let (a, b) = (xmm[index(i.op0_register())], source(&xmm));
                    xmm[index(i.op0_register())] = if a < b { a } else { b };
                    false
                }
                Mnemonic::Maxss => {
                    let (a, b) = (xmm[index(i.op0_register())], source(&xmm));
                    xmm[index(i.op0_register())] = if a > b { a } else { b };
                    false
                }
                Mnemonic::Mulss => {
                    xmm[index(i.op0_register())] *= source(&xmm);
                    false
                }
                Mnemonic::Movaps => {
                    xmm[index(i.op0_register())] = source(&xmm);
                    false
                }
                Mnemonic::Movss if i.op0_kind() == OpKind::Memory => {
                    // the angle's place is the last one pushed
                    assert_eq!(Register::ESP, i.memory_base());
                    *stack.last_mut().unwrap() = Some(xmm[index(i.op1_register())]);
                    false
                }
                Mnemonic::Movss => {
                    xmm[index(i.op0_register())] = source(&xmm);
                    false
                }
                Mnemonic::Cmp => {
                    assert_eq!(IMAGE + 12830086, i.memory_displacement32());
                    equal = !smoothing;
                    false
                }
                Mnemonic::Comiss => {
                    let (a, b) = (xmm[index(i.op0_register())], source(&xmm));
                    (above, below) = (a > b, a < b);
                    false
                }
                Mnemonic::Jne => !equal,
                Mnemonic::Ja => above,
                Mnemonic::Jbe => !above,
                Mnemonic::Jb => below,
                Mnemonic::Push => {
                    stack.push(None);
                    false
                }
                Mnemonic::Mov => false,
                Mnemonic::Call => {
                    assert_eq!((3175904, 4), (i.near_branch_target(), stack.len()));
                    assert_eq!(3158176, at);
                    return stack[1];
                }
                other => panic!("{other:?}"),
            };
            if jump {
                at = i.near_branch_target();
            }
            if at == 3158203 {
                // without a turn the part and the side are read again
                assert_eq!((part, side), (xmm[0], xmm[4]));
                return None;
            }
        }
    }

    #[test]
    fn a_small_turn_stays_in_the_view_or_turns_the_body_by_the_constant_and_a_larger_one_is_as_before()
     {
        const LEAST: f32 = 0.0015625;
        // above the largest turn the body can lose, 0.0782 degrees
        assert!(LEAST.to_degrees() > 0.0782);
        for smoothing in [true, false] {
            for small in [1e-7, 0.0003, 0.0015] {
                assert_eq!(None, turned(0.1, small, 1.0, smoothing));
                assert_eq!(Some(-LEAST), turned(0.1, small, -1.0, smoothing));
            }
            for side in [1.0, -1.0] {
                assert_eq!(Some(LEAST * side), turned(0.1, LEAST, side, smoothing));
                // the game allows no turn: prone and aiming, or a frame without time
                for part in [0.0003, LEAST, 0.3] {
                    assert_eq!(None, turned(0.0, part, side, smoothing));
                }
            }
        }
        for side in [1.0, -1.0] {
            assert_eq!(Some(0.0016 * side), turned(0.1, 0.0016, side, true));
            // this frame's speed allows less than the whole part, unless the smoothing is off
            assert_eq!(Some(0.1 * side), turned(0.1, 0.3, side, true));
            assert_eq!(Some(0.3 * side), turned(0.1, 0.3, side, false));
            // a speed below the constant doesn't leave the body behind
            assert_eq!(Some(LEAST * side), turned(0.001, 0.3, side, true));
            // the view is inside the range in which only the upper body turns
            assert_eq!(None, turned(0.1, -0.2, side, true));
            assert_eq!(None, turned(0.1, -0.2, side, false));
        }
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
