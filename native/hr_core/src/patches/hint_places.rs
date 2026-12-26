use crate::game::{Game, Outcome, check_all, h};

/// The game shows the red hint of at most 64 clues and dead animals at a time. With the tracks a herd leaves all 64 are in use, and tracks in front of the player have none (#2401). The hints are the last member of their
/// manager, so the number can grow without anything moving: this fix raises it to 127, the largest number the game's one-byte operands hold. The size of the manager's allocation and the seven places that count to 64 change.
/// The manager is made when a reserve loads, after this fix. Where many clues without ground marks lie, some tracks can still be without a hint.
/// Every value is checked before anything is written. The order of the writes keeps every first part harmless: the allocation first, the constructor, destructor and the clean-up after an exception, the loops over the made
/// places, and last the search for a free one, which only then can hand out a new place.
#[derive(Debug, Clone, Copy)]
pub struct HintPlaces {
    /// The writes in their order: the offset and the new bytes.
    pub writes: &'static [(u32, &'static str)],
    pub checks: &'static [(u32, &'static str)],
}

impl HintPlaces {
    pub const KNOWN: Self = Self {
        writes: &[
            // the allocation: 72 bytes and 127 places of 296
            (2662224, "20 93 00 00"),
            // construct, destroy, clean up
            (2662276, "7F"),
            (2661619, "7F"),
            (8685009, "7F"),
            // initialise, draw, colour: the low byte of each 32-bit count
            (2731959, "7F"),
            (2732025, "7F"),
            (2732445, "7F"),
            // the search for a free place
            (2731251, "7F"),
        ],
        checks: &[
            (2662221, "6A 10 68 48 4A 00 00 E8 57 4A 41 00 8B F8"),
            (
                2662265,
                "68 @2731216 68 @2729296 6A 40 68 28 01 00 00 8D 57 48",
            ),
            (2661613, "68 @2731216 6A 40 68 28 01 00 00 8D 4D 48 51"),
            (
                8685003,
                "68 @2731216 6A 40 68 28 01 00 00 8B 45 04 83 C0 48 50 E8 E7 1B FC FF",
            ),
            (2731955, "8D 7E 48 BD 40 00 00 00"),
            (2732018, "8D B7 68 01 00 00 BB 40 00 00 00"),
            (2732438, "8D 86 52 01 00 00 B9 40 00 00 00"),
            (
                2731232,
                "33 C0 8D 4A 48 80 39 00 74 0F 40 81 C1 28 01 00 00 83 F8 40 7C EF 33 C0 C3",
            ),
        ],
    };

    /// Checks every place, then writes them in order; nothing is written unless every check passed, and nothing after a refused write.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        for (n, (at, bytes)) in self.writes.iter().enumerate() {
            if !game.write(image.wrapping_add(*at), &h(bytes)) {
                return Err(format!(
                    "write {} of {} could not be made; the writes before it are harmless",
                    n + 1,
                    self.writes.len()
                ));
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::expect;

    const KNOWN: HintPlaces = HintPlaces::KNOWN;
    const IMAGE_SIZE: usize = 8_700_000;

    fn game() -> FakeGame {
        let mut memory = vec![0u8; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let bytes = expect(expected, IMAGE);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(IMAGE, memory)
    }

    #[test]
    fn the_size_fits_127_places_and_every_count_says_127() {
        let mut game = game();
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        let at =
            |offset: usize| u32::from_le_bytes(game.memory[offset..offset + 4].try_into().unwrap());
        assert_eq!(72 + 127 * 296, at(2662224));
        // three pushes and the compare take a signed byte, the three loads a whole number
        for offset in [2662276, 2661619, 8685009, 2731251] {
            assert_eq!(127, game.memory[offset]);
        }
        for offset in [2731959, 2732025, 2732445] {
            assert_eq!(127, at(offset));
        }
        // places are made before they are destroyed or looped over, and the search is raised last, or it would hand out places that were never made
        let order: Vec<u32> = game.writes.iter().map(|(at, _)| at - IMAGE).collect();
        assert_eq!(
            vec![
                2662224, 2662276, 2661619, 8685009, 2731959, 2732025, 2732445, 2731251
            ],
            order
        );
    }

    #[test]
    fn any_other_byte_at_a_checked_place_means_no_write() {
        for (n, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for i in 0..expect(expected, IMAGE).len() {
                let mut game = game();
                game.memory[*at as usize + i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn a_refused_write_stops_there() {
        for refused in 0..KNOWN.writes.len() {
            let mut game = game();
            game.refused = Some(refused);
            assert!(KNOWN.apply(&mut game).is_err());
            assert_eq!(refused + 1, game.writes.len());
        }
    }
}
