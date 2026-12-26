use crate::game::{Game, Outcome, check_all, h};

/// The game calculates collisions only in a square around the player, 8100 m wide, and removes objects from the calculation when they get outside it.
/// The players of a multiplayer game share a lodge at the door of the player who entered it first, so with the far lodge patch (`lodge_far`) a player who enters from a door more than half that width away, north-south or east-west,
/// builds the room outside the square and falls through its floor. Lodges are up to 5.1 km apart on one axis.
/// The square is made 12,000 m wide: one constant, which the game reads at one place when it starts its physics. Its height is set from other constants and stays.
pub struct LodgeFloor {
    /// The offset of the constant and its new value's bytes as hex.
    pub write: (u32, &'static str),
    pub checks: &'static [(u32, &'static str)],
}

impl LodgeFloor {
    pub const KNOWN: Self = Self {
        // 12000.0. The price holds for the whole hunt, not only in lodges: objects up to 6 km from the player stay in the calculation, and the steps each object's outline is stored in grow from about 12 to 18 cm
        write: (11_104_224, "00 80 3B 46"),
        checks: &[
            // the only place that reads the constant, when the physics starts: its address, then the value is passed to the call that sets the square's width
            (
                6_384_697,
                "F3 0F 10 05 @11104224 8D 4C 24 38 F3 0F 11 04 24 E8 91 81 11 00",
            ),
            // the constants the height is set from, and the width itself, 8100.0
            (11_104_216, "00 E0 DD 45 00 00 7A C4 00 20 FD 45"),
        ],
    };

    /// Checks every place, then writes the constant; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let (at, now) = self.write;
        if !game.write(image.wrapping_add(at), &h(now)) {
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

    const SIZE: usize = 11_105_000;

    fn game() -> FakeGame {
        let mut memory = vec![0; SIZE];
        for (at, expected) in LodgeFloor::KNOWN.checks {
            let b = expect(expected, IMAGE);
            memory[*at as usize..][..b.len()].copy_from_slice(&b);
        }
        FakeGame::new(IMAGE, memory)
    }

    fn float(game: &FakeGame, at: u32) -> f32 {
        f32::from_le_bytes(game.memory[at as usize..][..4].try_into().unwrap())
    }

    #[test]
    fn only_the_width_of_the_physics_world_changes_from_8100_to_12000_metres() {
        let mut game = game();
        let before = game.memory.clone();
        let at = LodgeFloor::KNOWN.write.0;
        assert_eq!(8100.0, float(&game, at));
        assert_eq!(Ok(()), LodgeFloor::KNOWN.apply(&mut game));
        assert_eq!(12000.0, float(&game, at));
        let outside = |i: usize| !(at as usize..at as usize + 4).contains(&i);
        assert!((0..SIZE).all(|i| !outside(i) || before[i] == game.memory[i]));
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (n, (at, expected)) in LodgeFloor::KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game();
                let len = expect(expected, IMAGE).len();
                game.memory[*at as usize + if last { len - 1 } else { 0 }] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    LodgeFloor::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn an_unreadable_place_a_second_application_and_a_refused_write_change_nothing() {
        for (n, (at, expected)) in LodgeFloor::KNOWN.checks.iter().enumerate() {
            let mut game = game();
            game.memory
                .truncate(*at as usize + expect(expected, IMAGE).len() - 1);
            assert_eq!(
                Err(format!("check {} could not be read", n + 1)),
                LodgeFloor::KNOWN.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut unknown = FakeGame::new(0, Vec::new());
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            LodgeFloor::KNOWN.apply(&mut unknown)
        );

        let mut twice = game();
        assert_eq!(Ok(()), LodgeFloor::KNOWN.apply(&mut twice));
        assert_eq!(
            Err("check 2 holds other values".to_string()),
            LodgeFloor::KNOWN.apply(&mut twice)
        );
        assert_eq!(1, twice.writes.len());

        let mut refused = game();
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the bytes could not be written, nothing was changed".to_string()),
            LodgeFloor::KNOWN.apply(&mut refused)
        );
        assert_eq!(8100.0, float(&refused, LodgeFloor::KNOWN.write.0));
    }
}
