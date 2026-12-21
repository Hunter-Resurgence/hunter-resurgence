use crate::game::{Game, Outcome, check_all, h};

/// A track (footprints, a blood trail, a bed) is drawn with ground marks from a pool of 600 shared by the tracks near the player. Each track remembers the marks it drew; when one was taken for a newer track (with the pool full,
/// the next track takes the one drawn first, often the one the player walks to) or ran out its life (about 15 hours on screen), the game deleted the track for good, even when the player walked up to it (#1611).
/// Two writes in place make that deletion the step the game takes when the player walks away from a track: the 4 bytes that clear the track's "in use" mark become a no-op, then the 5 bytes that start taking it out of the game's
/// index of tracks by place become a jump to where that step ends. The track is kept and drawn again when the player is within 25 m, and a track whose age is over still ends.
/// Every value is checked before anything is written, the no-op first: alone it keeps the track in use outside that index, where the game still draws, ages and ends it (the jump alone would leave a deleted track in the index).
pub struct LostTrack {
    /// The bytes written, in order: the offset from the image base and the new bytes as hex (each one is the start of a check). The jump is relative, so they do not depend on the image base.
    pub writes: &'static [(u32, &'static str)],
    pub checks: &'static [(u32, &'static str)],
}

impl LostTrack {
    pub const KNOWN: Self = Self {
        writes: &[
            // the clearing of the track's "in use" mark becomes a 4-byte no-op
            (2674847, "0F 1F 40 00"),
            // the start of the removal from the index (a read and a compare) becomes a jump to where the removal ends
            (2674860, "E9 04 01 00 00"),
        ],
        checks: &[
            // the test that finds a track lost (a call, then the jump taken when it is not lost), then the start of the lost case
            (2674828, "E8 6F 8A FD FF 84 C0 74 39 68"),
            // the clearing of the "in use" mark, the stack fix of the call before it, then the call that drops the track's marks
            (2674847, "83 66 08 FE 83 C4 04 55 E8 94 0E 00 00"),
            // the removal from the index: the track's place in it is read and tested (none: jump to the end), the removal, the count, the jump to the end
            (
                2674860,
                "8B 4E 04 3B CB 0F 84 FE 00 00 00 56 E8 B3 AD F7 FF B8 FF FF 00 00 89 5E 04 66 01 45 48 E9 E7 00 00 00",
            ),
            // the end, where every case of the track's update goes on: the age test reads the track's kind
            (2675125, "8B 46 3C F3 0F 10 40 50"),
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
                    "the bytes of write 2 could not be written; the no-op before it is in place"
                        .into()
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
        let mut memory = vec![0; 2_700_000];
        for (at, expected) in LostTrack::KNOWN.checks {
            let b = h(expected);
            memory[*at as usize..*at as usize + b.len()].copy_from_slice(&b);
        }
        FakeGame::new(IMAGE, memory)
    }

    fn check(at: u32) -> Vec<u8> {
        h(LostTrack::KNOWN
            .checks
            .iter()
            .find(|c| c.0 == at)
            .unwrap()
            .1)
    }

    fn i32_at(b: &[u8], at: usize) -> i32 {
        i32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    #[test]
    fn the_no_op_replaces_the_mark_clear_and_the_jump_lands_where_both_exits_of_the_removal_land() {
        let known = LostTrack::KNOWN;
        assert_eq!(2, known.writes.len());
        let (nop_site, nop) = known.writes[0];
        let (jump_site, jump) = known.writes[1];
        // the no-op covers the whole "and dword [esi+8], -2" a check starts with, and nothing after it
        assert_eq!(h("83 66 08 FE"), check(nop_site)[..4]);
        assert_eq!(h("0F 1F 40 00"), h(nop));
        // the jump covers the read and the compare (3 + 2 bytes), so the removal's first exit after them stays whole
        let removal = check(jump_site);
        assert_eq!(h("8B 4E 04 3B CB"), removal[..5]);
        let bytes = h(jump);
        assert_eq!((233, 5), (bytes[0], bytes.len()));
        let target = (jump_site as i32 + 5 + i32_at(&bytes, 1)) as u32;
        // the removal's two exits: the near "je" right after the compare, and the near "jmp" that ends it
        assert_eq!(h("0F 84"), removal[5..7]);
        assert_eq!(target, (jump_site as i32 + 11 + i32_at(&removal, 7)) as u32);
        let end = removal.len();
        assert_eq!(233, removal[end - 5]);
        assert_eq!(
            target,
            (jump_site as i32 + end as i32 + i32_at(&removal, end - 4)) as u32
        );
        // and a check sits where they lead
        assert!(known.checks.iter().any(|c| c.0 == target));
    }

    #[test]
    fn on_the_expected_bytes_only_the_two_writes_change_the_no_op_first() {
        let known = LostTrack::KNOWN;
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
        for (n, (at, expected)) in LostTrack::KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game();
                let i = *at as usize + if last { h(expected).len() - 1 } else { 0 };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    LostTrack::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        // the checks lie in rising order, so an image that ends inside check n reads every check before it
        for (n, (at, expected)) in LostTrack::KNOWN.checks.iter().enumerate() {
            let mut game = game();
            game.memory.truncate(*at as usize + h(expected).len() - 1);
            assert_eq!(
                Err(format!("check {} could not be read", n + 1)),
                LostTrack::KNOWN.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut unknown = FakeGame::new(0, vec![0; 2_700_000]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            LostTrack::KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn a_second_application_and_a_failed_write_change_nothing_more() {
        let mut game = game();
        assert_eq!(Ok(()), LostTrack::KNOWN.apply(&mut game));
        let memory = game.memory.clone();
        assert_eq!(
            Err("check 2 holds other values".to_string()),
            LostTrack::KNOWN.apply(&mut game)
        );
        assert_eq!(2, game.writes.len());
        assert_eq!(memory, game.memory);

        let mut refused = self::game();
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the bytes could not be written, nothing was changed".to_string()),
            LostTrack::KNOWN.apply(&mut refused)
        );
        assert_eq!(h("83 66 08 FE"), refused.memory[2674847..2674851]);
        assert_eq!(h("8B 4E 04 3B CB"), refused.memory[2674860..2674865]);

        // a refused second write leaves the no-op alone, never the jump alone
        let mut half = self::game();
        half.writes_allowed = 1;
        assert_eq!(
            Err(
                "the bytes of write 2 could not be written; the no-op before it is in place"
                    .to_string()
            ),
            LostTrack::KNOWN.apply(&mut half)
        );
        assert_eq!(h("0F 1F 40 00"), half.memory[2674847..2674851]);
        assert_eq!(h("8B 4E 04 3B CB"), half.memory[2674860..2674865]);
    }
}
