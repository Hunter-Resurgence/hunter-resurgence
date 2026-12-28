use crate::game::{Game, Outcome, check_all, h};

/// A player who enters a lodge in a multiplayer game more than 1 km from the lodge's shared position is handled apart: on the way in the move into the room uses the first player's door, not loaded yet, so he stays outside;
/// on the way out, when the door he came from is that far, the leave unloads the whole loaded world at once from the action's thread while the game draws it, and the game crashed.
/// The two jumps over those steps become jumps that always skip them (2 and 6 bytes in place), so such a player goes in from his own door and back to it like a near one.
/// Every value is checked before anything is written, the way out first (alone it skips only that unloading).
pub struct LodgeFar {
    /// The bytes written, in order: the offset from the image base and the new bytes as hex (each one is the start of a check).
    pub writes: &'static [(u32, &'static str)],
    pub checks: &'static [(u32, &'static str)],
}

impl LodgeFar {
    pub const KNOWN: Self = Self {
        writes: &[
            // the way out: the short jump over the unloading (when not farther) is always taken
            // the price: right after a far player leaves, the ground shows low detail until he moves a little
            (3428422, "EB 0D"),
            // the way in: the jump over the first move (when not farther) is always taken, and one nop
            (3429635, "E9 BE 00 00 00 90"),
        ],
        checks: &[
            // the way out, in the door action's update: the squared distance from the door he came from to the shared position is compared with 1 km squared (the address of that constant, after these bytes, moves with the image)
            (
                3428395,
                "F3 0F 5C 80 9C 00 00 00 F3 0F 59 C9 F3 0F 59 C0 F3 0F 58 C8 0F 2F 0D",
            ),
            // the short jump over the unloading, then the start of the world's address (the rest of it moves with the image)
            (3428422, "76 0D 8B 0D"),
            // the unloading call (the world's 19th function) and where the jump lands, 13 bytes after its end
            (3428430, "8B 01 8B 50 48 FF D2 8D 44 24 2C"),
            // the way in: the start of the function that handles the host's answer to the door action (the lodge mark patch's first check)
            (3428784, "55 8B EC 83 E4 F8 6A FF 68"),
            // the squared distance from the player to the shared position is loaded and compared with 1 km squared
            (3429622, "F3 0F 10 44 24 18 0F 2F 05"),
            // the jump over the first move, then the first move's start
            (3429635, "0F 86 BD 00 00 00 0F 57 C0 F3 0F 10 0D"),
            // where both ways meet, 189 bytes after the old jump's end (190 after the new, one byte shorter)
            (3429830, "C7 84 24 B0 00 00 00 FF FF FF FF"),
        ],
    };

    /// Checks every place, then writes the bytes in order; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        for (i, (site, now)) in self.writes.iter().enumerate() {
            if !game.write(image.wrapping_add(*site), &h(now)) {
                return Err(if i == 0 {
                    "the bytes could not be written, nothing was changed".into()
                } else {
                    format!(
                        "the bytes of write {} could not be written; the {i} before it (the way out) {} in place",
                        i + 1,
                        if i == 1 { "is" } else { "are" }
                    )
                });
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};

    fn game() -> FakeGame {
        let mut memory = vec![0; 3_600_000];
        for (at, expected) in LodgeFar::KNOWN.checks {
            let b = h(expected);
            memory[*at as usize..*at as usize + b.len()].copy_from_slice(&b);
        }
        FakeGame::new(IMAGE, memory)
    }

    fn check(at: u32) -> Vec<u8> {
        h(LodgeFar::KNOWN.checks.iter().find(|c| c.0 == at).unwrap().1)
    }

    fn i32_at(b: &[u8], at: usize) -> i32 {
        i32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    #[test]
    fn each_write_turns_its_conditional_jump_into_one_to_the_same_target() {
        let known = LodgeFar::KNOWN;
        assert_eq!(2, known.writes.len());
        for (site, now) in known.writes {
            let was = check(*site);
            let bytes = h(now);
            let (was_end, now_end, was_target, now_target) = if was[0] == 118 {
                (2, 2, 2 + was[1] as i8 as i32, 2 + bytes[1] as i8 as i32)
            } else {
                (6, 5, 6 + i32_at(&was, 2), 5 + i32_at(&bytes, 1))
            };
            assert_eq!(if was[0] == 118 { 235 } else { 233 }, bytes[0]);
            assert_eq!(was_target, now_target);
            assert_eq!(was_end, bytes.len());
            assert!(bytes[now_end..].iter().all(|b| *b == 144));
        }
        let leave = known.writes[0];
        assert_eq!(
            3428430 + 7,
            (leave.0 as i32 + 2 + h(leave.1)[1] as i8 as i32) as u32
        );
        let entry = known.writes[1];
        assert_eq!(
            3429830,
            (entry.0 as i32 + 5 + i32_at(&h(entry.1), 1)) as u32
        );
    }

    #[test]
    fn on_the_expected_bytes_only_the_two_jumps_change_the_leave_first() {
        let known = LodgeFar::KNOWN;
        let mut game = game();
        let before = game.memory.clone();
        assert_eq!(Ok(()), known.apply(&mut game));
        assert_eq!(
            known
                .writes
                .iter()
                .map(|(s, n)| (IMAGE + s, h(n)))
                .collect::<Vec<_>>(),
            game.writes
        );
        for i in 0..before.len() {
            let changed = known
                .writes
                .iter()
                .any(|(s, n)| (*s as usize..*s as usize + h(n).len()).contains(&i));
            if !changed {
                assert_eq!(before[i], game.memory[i]);
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (n, (at, expected)) in LodgeFar::KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game();
                let i = *at as usize + if last { h(expected).len() - 1 } else { 0 };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    LodgeFar::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        // the checks lie in rising order, so an image that ends inside check n reads every check before it
        for (n, (at, expected)) in LodgeFar::KNOWN.checks.iter().enumerate() {
            let mut game = game();
            game.memory.truncate(*at as usize + h(expected).len() - 1);
            assert_eq!(
                Err(format!("check {} could not be read", n + 1)),
                LodgeFar::KNOWN.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut unknown = FakeGame::new(0, vec![0; 3_600_000]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            LodgeFar::KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn a_second_application_and_a_failed_write_change_nothing_more() {
        let mut game = game();
        assert_eq!(Ok(()), LodgeFar::KNOWN.apply(&mut game));
        let memory = game.memory.clone();
        assert_eq!(
            Err("check 2 holds other values".to_string()),
            LodgeFar::KNOWN.apply(&mut game)
        );
        assert_eq!(2, game.writes.len());
        assert_eq!(memory, game.memory);

        let mut refused = self::game();
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the bytes could not be written, nothing was changed".to_string()),
            LodgeFar::KNOWN.apply(&mut refused)
        );
        assert_eq!(h("0F 86 BD 00 00 00"), refused.memory[3429635..3429641]);
        assert_eq!(h("76 0D"), refused.memory[3428422..3428424]);

        let mut half = self::game();
        half.writes_allowed = 1;
        assert_eq!(
            Err("the bytes of write 2 could not be written; the 1 before it (the way out) is in place".to_string()),
            LodgeFar::KNOWN.apply(&mut half)
        );
        assert_eq!(h("EB 0D"), half.memory[3428422..3428424]);
        assert_eq!(h("0F 86 BD 00 00 00"), half.memory[3429635..3429641]);
    }
}
