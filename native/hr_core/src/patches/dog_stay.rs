use crate::game::{Game, Outcome, check_all, h};

/// A dog that follows a track gives itself orders: "stay" while it points at an animal, "sit" and "stay" while it waits for its hunter. The game took the "stay" back only when the tracking ended in the very moment of pointing.
/// Ended a moment later (the animal walked on and was lost, harvested, or the hunter fired), the order stayed, and the dog stood where it was until the hunter called it or was 150 m away.
/// The "stay" byte is only ever tested for zero, so the dog's own orders get bits of their own in it: 2 for its "stay", 4 for its "sit". The player's "stay" is the game's 1. The end of the tracking, in whatever state, takes back exactly the dog's own two and leaves the player's.
/// The player's "stay" order was passed over while the byte was not zero, so also while only the dog had set it; it is now passed over only when he gave it before.
/// Four places are overwritten in place, each with the same number of bytes. Every value is checked before anything is written.
pub struct DogStay {
    /// Where the dog that waits for its hunter orders itself to stay.
    pub wait: u32,
    /// Where the dog that starts pointing orders itself to stay.
    pub point: u32,
    /// Where the end of the tracking clears two marks of the dog's posture, then the "stay" of a dog that points.
    pub end: u32,
    /// Where the player's "stay" order looks whether the dog stays already.
    pub order: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl DogStay {
    pub const KNOWN: Self = Self {
        wait: 3780405,
        point: 3783406,
        end: 3787096,
        order: 1859276,
        checks: &[
            // the waiting dog: the state, its "sit" and its "stay"
            (
                3780388,
                "C7 83 AC 00 00 00 08 00 00 00 C6 80 B0 05 00 00 01 C6 80 B2 05 00 00 01",
            ),
            // the pointing dog: its "stay" and the state
            (
                3783406,
                "C6 82 B2 05 00 00 01 C7 83 AC 00 00 00 0B 00 00 00",
            ),
            // the end of the tracking: ebx is zero, eax the dog's character
            (3787035, "53 33 DB 56 8B F1"),
            (
                3787091,
                "E8 78 55 FE FF 8B 88 5C 03 00 00 88 99 0C 02 00 00 8B 90 5C 03 00 00 88 9A 0D 02 00 00 83 BE AC 00 00 00 0B 75 06 88 98 B2 05 00 00",
            ),
            // the player's "stay" order
            (1859276, "80 B8 B2 05 00 00 00 0F 85 E5 05 00 00"),
            // his "sit" and "lie down" put the byte back as they found it
            (1857853, "8A 90 B2 05 00 00"),
            (1858054, "8A 4C 24 17 88 88 B2 05 00 00"),
            (1858447, "8A 90 B2 05 00 00"),
            (1858560, "8A 4C 24 17 88 88 B2 05 00 00"),
            // what calls the dog back, what makes it heel and the dog's own way back only ask whether the byte is zero
            (3998142, "38 9E B2 05 00 00 74 0B"),
            (3998602, "8A 87 B2 05 00 00 84 C0 0F 85"),
            (3784286, "80 BE B2 05 00 00 00 0F 84"),
        ],
    };

    /// `or byte [eax+1458], 6`: the waiting dog's own "stay" and "sit" (was `mov .., 1`).
    pub const WAIT: &'static str = "80 88 B2 05 00 00 06";
    /// `or byte [edx+1458], 2`: the pointing dog's own "stay" (was `mov .., 1`).
    pub const POINT: &'static str = "80 8A B2 05 00 00 02";
    /// The two marks cleared in one write; a "sit" of the dog's own taken back; both of its bits cleared; a filler.
    pub const END: &'static str = "8B 88 5C 03 00 00 66 89 99 0C 02 00 00 F6 80 B2 05 00 00 04 74 06 88 98 B0 05 00 00 80 A0 B2 05 00 00 F9 0F 1F 40 00";
    /// `test byte [eax+1458], 1`: only the player's own "stay" counts as given (was `cmp .., 0`; the jump after it stays).
    pub const ORDER: &'static str = "F6 80 B2 05 00 00 01";

    /// Checks every place, then writes the four; nothing is written unless every check passed.
    /// The order matters should a write fail: with the first two alone, or with the first three, the game does nothing worse than without the fix.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        for (at, bytes) in [
            (self.wait, Self::WAIT),
            (self.point, Self::POINT),
            (self.end, Self::END),
            (self.order, Self::ORDER),
        ] {
            if !game.write(image.wrapping_add(at), &h(bytes)) {
                return Err("the bytes could not be written".into());
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use iced_x86::{Code, Decoder, DecoderOptions, Instruction, Register};

    const SITES: [(u32, &str); 4] = [
        (DogStay::KNOWN.wait, DogStay::WAIT),
        (DogStay::KNOWN.point, DogStay::POINT),
        (DogStay::KNOWN.end, DogStay::END),
        (DogStay::KNOWN.order, DogStay::ORDER),
    ];

    fn game() -> FakeGame {
        let mut memory = vec![0; 4_000_000];
        for (at, expected) in DogStay::KNOWN.checks {
            let b = h(expected);
            memory[*at as usize..][..b.len()].copy_from_slice(&b);
        }
        FakeGame::new(IMAGE, memory)
    }

    fn decode(bytes: &[u8]) -> Vec<Instruction> {
        Decoder::new(32, bytes, DecoderOptions::NONE)
            .into_iter()
            .collect()
    }

    /// The dog's "sit" and "stay" bytes after the end of the tracking, by running the new code's instructions on them.
    fn after_the_end(sit: u8, stay: u8) -> (u8, u8) {
        let code = decode(&h(DogStay::END));
        let (mut sit, mut stay, mut zero, mut at) = (sit, stay, false, 0);
        while let Some(i) = code.iter().find(|i| i.ip32() == at) {
            at = i.next_ip32();
            let place = i.memory_displacement32();
            match i.code() {
                Code::Mov_r32_rm32 => assert_eq!((Register::ECX, 860), (i.op0_register(), place)),
                Code::Mov_rm16_r16 => {
                    assert_eq!((Register::ECX, 524), (i.memory_base(), place));
                    assert_eq!(Register::BX, i.op1_register());
                }
                Code::Test_rm8_imm8 => {
                    assert_eq!((Register::EAX, 1458), (i.memory_base(), place));
                    zero = stay & i.immediate8() == 0;
                }
                Code::Je_rel8_32 if zero => at = i.near_branch32(),
                Code::Je_rel8_32 | Code::Nop_rm32 => {}
                Code::Mov_rm8_r8 => {
                    assert_eq!((Register::EAX, 1456), (i.memory_base(), place));
                    assert_eq!(Register::BL, i.op1_register());
                    sit = 0;
                }
                Code::And_rm8_imm8 => {
                    assert_eq!((Register::EAX, 1458), (i.memory_base(), place));
                    stay &= i.immediate8();
                }
                other => panic!("{other:?}"),
            }
        }
        assert_eq!(39, at, "the end is not reached");
        (sit, stay)
    }

    #[test]
    fn the_end_of_the_tracking_takes_back_the_dogs_own_orders_and_keeps_the_players() {
        let own_stay = h(DogStay::POINT)[6];
        let own_both = h(DogStay::WAIT)[6];
        // (sit, stay) before and after
        for (before, after) in [
            // a dog that pointed; one that waited
            ((0, own_stay), (0, 0)),
            ((1, own_both), (0, 0)),
            // the player's "sit" to a dog that points, or that walks on after it pointed
            ((1, own_stay), (1, 0)),
            // the player's "stay" alone, and given in the same moment as the dog's own
            ((0, 1), (0, 1)),
            ((0, 1 | own_stay), (0, 1)),
            // led into a blind (the game's "sit" and "stay"), and no order
            ((1, 1), (1, 1)),
            ((0, 0), (0, 0)),
        ] {
            assert_eq!(after, after_the_end(before.0, before.1), "{before:?}");
        }
    }

    #[test]
    fn the_players_stay_is_passed_over_only_when_he_gave_it_before() {
        let order = decode(&h(DogStay::ORDER))[0];
        assert_eq!(Code::Test_rm8_imm8, order.code());
        let given = |stay: u8| stay & order.immediate8() != 0;
        assert!(given(1));
        assert!(!given(0));
        assert!(!given(h(DogStay::POINT)[6]));
        assert!(!given(h(DogStay::WAIT)[6]));
    }

    #[test]
    fn only_whole_checked_instructions_change_each_for_as_many_bytes() {
        let mut game = game();
        let before = game.memory.clone();
        assert_eq!(Ok(()), DogStay::KNOWN.apply(&mut game));
        assert_eq!(
            SITES
                .iter()
                .map(|(at, bytes)| (IMAGE + at, h(bytes)))
                .collect::<Vec<_>>(),
            game.writes
        );
        for (at, bytes) in SITES {
            let (at, len) = (at as usize, h(bytes).len());
            let (start, checked) = DogStay::KNOWN
                .checks
                .iter()
                .map(|(start, b)| (*start as usize, h(b)))
                .find(|(start, b)| *start <= at && at + len <= start + b.len())
                .expect("a site is not inside one check");
            let ends: Vec<usize> = decode(&checked)
                .iter()
                .map(|i| start + i.next_ip32() as usize)
                .collect();
            assert!(at == start || ends.contains(&at), "{at} is inside one");
            assert!(ends.contains(&(at + len)), "{at} ends inside one");
        }
        for (at, bytes) in SITES {
            let place = at as usize..at as usize + h(bytes).len();
            game.memory[place.clone()].copy_from_slice(&before[place]);
        }
        assert!(before == game.memory, "something else changed");
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        for (n, (at, expected)) in DogStay::KNOWN.checks.iter().enumerate() {
            for byte in 0..h(expected).len() {
                let mut game = game();
                game.memory[*at as usize + byte] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    DogStay::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn an_unknown_image_a_second_application_and_a_failed_write_are_reported() {
        let mut unknown = FakeGame::new(0, vec![0; 4_000_000]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            DogStay::KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());

        let mut twice = game();
        assert_eq!(Ok(()), DogStay::KNOWN.apply(&mut twice));
        assert_eq!(
            Err("check 1 holds other values".to_string()),
            DogStay::KNOWN.apply(&mut twice)
        );
        assert_eq!(4, twice.writes.len());

        for failed in 0..4 {
            let mut refused = game();
            refused.refused = Some(failed);
            assert_eq!(
                Err("the bytes could not be written".to_string()),
                DogStay::KNOWN.apply(&mut refused)
            );
            assert_eq!(failed + 1, refused.writes.len(), "goes on after a failure");
        }
    }
}
