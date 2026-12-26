use crate::game::{Game, Outcome, check_all, h};

/// The host's answer to a trophy lodge door's action set the player's "in a lodge" mark to the opposite of his current mark instead of the action's direction (enter or leave).
/// A second player let into the same lodge lands at its door with the mark already set, and his door action toggles it off while he stands inside, so each of the two players' games hides the other's body.
/// 13 bytes of that code are overwritten in place so the new value is the action's direction: set for enter, clear for leave. Every value is checked before anything is written.
/// Without the fix the toggling player's mark stays inverted after he leaves the lodge, until his game restarts.
pub struct LodgeFlag {
    /// Offset from the image base of the first of the 13 bytes.
    pub site: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl LodgeFlag {
    pub const KNOWN: Self = Self {
        site: 3429097,
        checks: &[
            // the start of the function that handles the host's answer to the door action
            (3428784, "55 8B EC 83 E4 F8 6A FF 68"),
            // the callback's object is kept in esi (the action's own object is 196 bytes before it)
            (3428850, "8B F1 89 74 24 14 38 5D"),
            // the player's current mark is read (shifted down 8, one bit) and kept
            (3429032, "C1 EA 08 80 E2 01 88 54 24 13"),
            // the code that is replaced, then the mark's bit and the call that sets or clears it
            (
                3429097,
                "38 5C 24 13 8B 00 0F 94 C2 0F B6 CA 51 B9 00 01 00 00 E8 80 3B E8 FF",
            ),
        ],
    };

    /// The 13 bytes of the game (set = the current mark is clear).
    pub const WAS: &'static str = "38 5C 24 13 8B 00 0F 94 C2 0F B6 CA 51";
    /// What they become (set = the action's direction byte, at 44 bytes after the callback's object, is not zero; the player is loaded first, and one nop fills the end).
    pub const NOW: &'static str = "8B 00 38 5E 2C 0F 95 C2 0F B6 CA 51 90";

    /// Checks every place, then writes the bytes; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        if game.write(image.wrapping_add(self.site), &h(Self::NOW)) {
            Ok(())
        } else {
            Err("the bytes could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};

    fn game() -> FakeGame {
        let mut memory = vec![0; 3_600_000];
        for (at, expected) in LodgeFlag::KNOWN.checks {
            let b = h(expected);
            memory[*at as usize..*at as usize + b.len()].copy_from_slice(&b);
        }
        FakeGame::new(IMAGE, memory)
    }

    #[test]
    fn the_new_bytes_set_the_mark_from_the_actions_direction_and_fill_the_same_space() {
        let known = LodgeFlag::KNOWN;
        let was = h(LodgeFlag::WAS);
        let now = h(LodgeFlag::NOW);
        assert_eq!(13, was.len());
        assert_eq!(was.len(), now.len());
        let last = known.checks[known.checks.len() - 1];
        assert_eq!(known.site, last.0);
        assert_eq!(was, h(last.1)[..was.len()]);
        assert_eq!(h("8B 00 38 5E 2C 0F 95 C2 0F B6 CA 51 90"), now);
        assert_eq!(240 - 196, now[4]);
        assert_eq!(148, was[7]);
        assert_eq!(149, now[6]);
    }

    #[test]
    fn on_the_expected_bytes_only_the_thirteen_bytes_change() {
        let known = LodgeFlag::KNOWN;
        let mut game = game();
        let before = game.memory.clone();
        assert_eq!(Ok(()), known.apply(&mut game));
        assert_eq!(vec![(IMAGE + known.site, h(LodgeFlag::NOW))], game.writes);
        let site = known.site as usize;
        for i in 0..before.len() {
            if i < site || i >= site + 13 {
                assert_eq!(before[i], game.memory[i]);
            }
        }
        assert_eq!(h(LodgeFlag::NOW), game.memory[site..site + 13]);
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (n, (at, expected)) in LodgeFlag::KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game();
                let i = *at as usize + if last { h(expected).len() - 1 } else { 0 };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    LodgeFlag::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        // the checks lie in rising order, so an image that ends inside check n reads every check before it
        for (n, (at, expected)) in LodgeFlag::KNOWN.checks.iter().enumerate() {
            let mut game = game();
            game.memory.truncate(*at as usize + h(expected).len() - 1);
            assert_eq!(
                Err(format!("check {} could not be read", n + 1)),
                LodgeFlag::KNOWN.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut unknown = FakeGame::new(0, vec![0; 3_600_000]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            LodgeFlag::KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn a_second_application_and_a_failed_write_change_nothing() {
        let mut game = game();
        assert_eq!(Ok(()), LodgeFlag::KNOWN.apply(&mut game));
        let memory = game.memory.clone();
        assert_eq!(
            Err("check 4 holds other values".to_string()),
            LodgeFlag::KNOWN.apply(&mut game)
        );
        assert_eq!(1, game.writes.len());
        assert_eq!(memory, game.memory);

        let mut refused = self::game();
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the bytes could not be written".to_string()),
            LodgeFlag::KNOWN.apply(&mut refused)
        );
        let site = LodgeFlag::KNOWN.site as usize;
        assert_eq!(h(LodgeFlag::WAS), refused.memory[site..site + 13]);
    }
}
