use crate::game::{Game, Outcome, check_all};

/// When an animal group moves on, the game lists the places it may go to around its leader and takes one with `random % (number of places - 1)`: with exactly one place the divisor is 0 and the game closes (#1754).
/// One write in place replaces the instructions that make the random number and divide it: the number is made by two shifts instead, which leaves room to skip the division when the divisor is 0, so that the only place is taken.
/// With two or more places the pick is the same as before. The new bytes depend neither on the image base nor on a page.
/// The game's pick never takes the last place, as it divides by the number of places less one; that is kept on purpose. Known from a ptarmigan group moving on: it closes the single player's game or the host's.
pub struct MigrationSpot {
    /// The offset of the replaced instructions from the image base and their new bytes; they lie in a check.
    pub site: u32,
    pub now: &'static [u8],
    pub checks: &'static [(u32, &'static str)],
}

impl MigrationSpot {
    pub const KNOWN: Self = Self {
        site: 2523476,
        // shl eax,1; shr eax,17; cdq; jecxz over the division; idiv ecx; nop
        now: &[
            0xD1, 0xE0, 0xC1, 0xE8, 0x11, 0x99, 0xE3, 0x02, 0xF7, 0xF9, 0x90,
        ],
        // one block: the empty list leaves first, the divisor is the number of places - 1, the random state is stored, then the instructions replaced, the read of the list again, the pick with the result as index, and the next
        // test, which sets the flags anew
        checks: &[(
            2523419,
            "8B 8B 24 12 00 00 8B 83 28 12 00 00 3B C8 75 0C 32 C0 5F 5E 5D 5B 83 C4 14 C2 08 00 \
             2B C1 C1 F8 02 8D 48 FF A1 @16307704 69 C0 FD 43 03 00 05 C3 9E 26 00 A3 @16307704 \
             C1 F8 10 25 FF 7F 00 00 99 F7 F9 8B 83 24 12 00 00 8B 4D 18 8B 04 90 DB 40 04 DB 45 18 85 C9",
        )],
    };

    /// Checks the place, then writes it; nothing is written unless the check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        if !game.write(image.wrapping_add(self.site), self.now) {
            return Err("the bytes could not be written, nothing was changed".into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::expect;

    fn block() -> (usize, Vec<u8>) {
        let (at, text) = MigrationSpot::KNOWN.checks[0];
        (at as usize, expect(text, IMAGE))
    }

    fn game_at(image: u32) -> FakeGame {
        let mut memory = vec![0; 3_000_000];
        let (at, text) = MigrationSpot::KNOWN.checks[0];
        let bytes = expect(text, image);
        memory[at as usize..][..bytes.len()].copy_from_slice(&bytes);
        FakeGame::new(image, memory)
    }

    fn game() -> FakeGame {
        game_at(IMAGE)
    }

    #[test]
    fn the_new_bytes_take_the_place_of_whole_instructions_and_skip_only_the_division() {
        let known = MigrationSpot::KNOWN;
        let (at, bytes) = block();
        let start = known.site as usize - at;
        // sar 16, and 7FFFh, cdq, idiv ecx
        assert_eq!(
            crate::game::h("C1 F8 10 25 FF 7F 00 00 99 F7 F9"),
            bytes[start..start + known.now.len()]
        );
        // the jump over the division lands on the last new byte, a no-op, right after the 2-byte "idiv ecx"
        let jump = known.now.iter().position(|b| *b == 0xE3).unwrap();
        let target = jump + 2 + known.now[jump + 1] as usize;
        assert_eq!([0xF7, 0xF9], known.now[jump + 2..target]);
        assert_eq!([0x90], known.now[target..]);
    }

    /// Runs the new instructions on a random state and a divisor and gives `edx`, the index picked. `edx` starts with a value that is not the result, as in the game.
    fn pick(code: &[u8], state: u32, ecx: i32) -> i32 {
        let (mut eax, mut edx, mut at) = (state, 0x1234_5678_u32, 0);
        while at < code.len() {
            at += match code[at..] {
                [0xD1, 0xE0, ..] => {
                    eax <<= 1;
                    2
                }
                [0xC1, 0xE8, n, ..] => {
                    eax >>= n;
                    3
                }
                [0x99, ..] => {
                    edx = ((eax as i32) >> 31) as u32;
                    1
                }
                [0xE3, over, ..] => 2 + if ecx == 0 { usize::from(over) } else { 0 },
                [0xF7, 0xF9, ..] => {
                    let dividend = (u64::from(edx) << 32 | u64::from(eax)) as i64;
                    let quotient = dividend / i64::from(ecx);
                    assert!(i32::try_from(quotient).is_ok(), "the division faults");
                    (eax, edx) = (quotient as u32, (dividend % i64::from(ecx)) as u32);
                    2
                }
                [0x90, ..] => 1,
                _ => panic!("unknown instruction at {at}"),
            };
        }
        edx as i32
    }

    #[test]
    fn one_place_is_taken_and_more_are_picked_as_before() {
        let code = MigrationSpot::KNOWN.now;
        // states of both signs, with each end of the bits the old instructions took
        let states = [
            0,
            1,
            0xFFFF,
            0x1_0000,
            0x2_0000,
            0x7FFF_0000,
            0x7FFF_FFFF,
            0x8000_0000,
            0x8001_0000,
            0xFFFE_FFFF,
            0xFFFF_FFFF,
            0x1234_5678,
            0x9ABC_DEF0,
        ];
        for state in states {
            // the divisor is the number of places - 1
            assert_eq!(0, pick(code, state, 0));
            for ecx in [1, 2, 3, 95, 40_000] {
                let before = ((state as i32 >> 16) & 0x7FFF) % ecx;
                assert_eq!(before, pick(code, state, ecx), "{state:#x} % {ecx}");
            }
        }
    }

    #[test]
    fn on_the_expected_bytes_only_the_one_write_changes() {
        let known = MigrationSpot::KNOWN;
        for image in [IMAGE, 134217728] {
            let mut game = game_at(image);
            let mut expected = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            assert_eq!(vec![(image + known.site, known.now.to_vec())], game.writes);
            let start = known.site as usize;
            expected[start..start + known.now.len()].copy_from_slice(known.now);
            assert_eq!(expected, game.memory);
        }
    }

    #[test]
    fn another_value_an_unreadable_place_or_a_refused_write_changes_nothing() {
        let (at, bytes) = block();
        let known = MigrationSpot::KNOWN;
        for i in [0, bytes.len() - 1] {
            let mut game = game();
            game.memory[at + i] = game.memory[at + i].wrapping_add(1);
            assert_eq!(
                Err("check 1 holds other values".to_string()),
                known.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut short = game();
        short.memory.truncate(at + bytes.len() - 1);
        assert_eq!(
            Err("check 1 could not be read".to_string()),
            known.apply(&mut short)
        );
        let mut unknown = FakeGame::new(0, vec![0; 3_000_000]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            known.apply(&mut unknown)
        );
        let mut refused = game();
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the bytes could not be written, nothing was changed".to_string()),
            known.apply(&mut refused)
        );
        assert!(short.writes.is_empty() && unknown.writes.is_empty());
        assert_eq!(game().memory, refused.memory);
    }
}
