use crate::game::{Game, Outcome, check_all};

/// Each time the game sets up a reserve (and a lodge), its function for the reserve's global data loads the locations `global\reserves\antlers_reserve_0` to `_10`, a loop that counts the number in a register up to 11. A content folder can ship archives for
/// the antlers of a species of its own under the name of the next one, `_11`; that name is free (no reserve has one, and a location the game does not find is skipped). The loop's bound, one byte, becomes 12, so that location is loaded on every reserve
/// and in the lodge, event or not. Every place and the format string of the path are checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct AntlerLocation {
    /// Offset of the loop's bound (the immediate of the compare).
    pub bound: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// The loop's bound afterwards: the number of locations it asks for (11 before).
const NEW: u8 = 12;

impl AntlerLocation {
    pub const KNOWN: Self = Self {
        bound: 2746286,
        checks: &[
            // the loop's start (the counter cleared, the path format pushed) up to the call that loads one location
            (
                2746242,
                "33 F6 56 68 @10903800 8D 4C 24 3C 68 00 02 00 00 51 FF D7",
            ),
            // the call of the load, then the counter's increment, the compare with the bound and the jump back
            (2746280, "50 FF D2 46 83 FE 0B 72 D3"),
            // the path format
            (
                10903800,
                "67 6C 6F 62 61 6C 5C 72 65 73 65 72 76 65 73 5C 61 6E 74 6C 65 72 73 5F 72 65 73 65 72 76 65 5F 25 64 00",
            ),
        ],
    };

    /// Checks every place, then writes the new bound; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        if game.write(image.wrapping_add(self.bound), &[NEW]) {
            Ok(())
        } else {
            Err("the new bound could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::expect;

    const OLD: u8 = 11;
    const KNOWN: AntlerLocation = AntlerLocation::KNOWN;
    const IMAGE_SIZE: usize = 11_000_000;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; IMAGE_SIZE];
        for (at, spec) in KNOWN.checks {
            let e = expect(spec, image);
            memory[*at as usize..][..e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_bound_is_the_one_byte_of_the_checked_compare_and_only_it_changes() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            let before = g.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut g));
            assert_eq!(vec![(image + KNOWN.bound, vec![12])], g.writes);
            // the byte written is the checked compare's immediate, in the place the checks give it
            let (at, spec) = KNOWN.checks[1];
            assert_eq!(
                &[0x83, 0xFE, OLD],
                &before[(KNOWN.bound - 2) as usize..][..3]
            );
            assert_eq!(KNOWN.bound, at + 6);
            assert_eq!(expect(spec, image)[6], OLD);
            for (i, b) in before.iter().enumerate() {
                if i != KNOWN.bound as usize {
                    assert_eq!(*b, g.memory[i]);
                }
            }
            assert_eq!(NEW, g.memory[KNOWN.bound as usize]);
        }
    }

    #[test]
    fn any_other_value_in_any_checked_place_writes_nothing_at_all() {
        for image in [IMAGE, 134217728] {
            for (n, (at, spec)) in KNOWN.checks.iter().enumerate() {
                for i in 0..expect(spec, image).len() {
                    let mut g = game(image);
                    g.memory[*at as usize + i] ^= 1;
                    assert_eq!(
                        Err(format!("check {} holds other values", n + 1)),
                        KNOWN.apply(&mut g)
                    );
                    assert!(g.writes.is_empty());
                }
            }
        }
    }

    #[test]
    fn another_exe_an_unreadable_image_and_a_failed_write_write_nothing() {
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
        let mut no_write = game(IMAGE);
        no_write.writes_allowed = 0;
        assert_eq!(
            Err("the new bound could not be written".into()),
            KNOWN.apply(&mut no_write)
        );
        for g in [&other, &short, &unknown, &no_write] {
            assert!(g.writes.is_empty());
        }
        assert_eq!(OLD, no_write.memory[KNOWN.bound as usize]);
    }
}
