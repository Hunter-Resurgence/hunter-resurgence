use crate::game::{Game, Outcome, check_all};

/// How many points the ground marks of one kind may have in a frame; the game's own limit is 2048. The widest footprints but one species' need at most about 10200 for all 600 marks of the pool.
/// It does not hold all 600 marks of a blood trail or of the species with the largest footprints. Raising it takes about 7 MB of the game's memory, and drawing the extra marks 0.1 to 0.4 ms a frame.
const POINTS: u32 = 16_384;
const LIMIT: [u8; 4] = POINTS.to_le_bytes();
/// The same limit in bytes: a point takes 36.
const SIZE: [u8; 4] = (POINTS * 36).to_le_bytes();

/// A track (footprints, a blood trail, a bed) is drawn with ground marks from a pool of 600 shared by the tracks near the player. Each track remembers the marks it drew; when one was taken for a newer track (with the pool full,
/// the next track takes the one drawn first, often the one the player walks to) or ran out its life (about 15 hours on screen), the game deleted the track for good, even when the player walked up to it (#1611).
/// Two writes in place make that deletion the step the game takes when the player walks away from a track: the 4 bytes that clear the track's "in use" mark become a no-op, then the 5 bytes that start taking it out of the game's
/// index of tracks by place become a jump to where that step ends. The track is kept and drawn again when the player is within 25 m, and a track whose age is over still ends.
/// The game also drew at most 2048 points of ground marks, about 180 of the 600 marks, and left the rest out. Tracks that are kept take marks from each other, so which marks were left out changed all the time and nearly every print
/// blinked. Three more writes raise that limit to [`POINTS`]: the size of the buffer the points go into, the capacity the game notes for it, and the test that leaves a mark out. The game makes the buffer once, in its own code, so
/// this needs the suspended start every fix has.
/// Every value is checked before anything is written. The order keeps every first part of the writes harmless alone: the larger buffer comes before the test that lets more points into it, and the no-op before the jump (the no-op alone
/// keeps the track in use outside that index, where the game still draws, ages and ends it; the jump alone would leave a deleted track in the index).
/// Alone it still leaves a gentle blink when more than 600 marks are wanted near the player (`track_jam` stops that), and two tracks can clear each other for the rest of a hunt after 15 pictures (`track_pictures`). The HunterMate's crosses are copies, so a cross with no print was the sign of the fault.
pub struct LostTrack {
    /// The bytes written, in order: the offset from the image base and the new bytes (each one lies in a check). The jump is relative, so they do not depend on the image base.
    pub writes: &'static [(u32, &'static [u8])],
    pub checks: &'static [(u32, &'static str)],
}

impl LostTrack {
    pub const KNOWN: Self = Self {
        writes: &[
            // the size of the ground marks' buffer
            (5944061, &SIZE),
            // the capacity noted for it
            (5944083, &LIMIT),
            // the test that leaves a mark out when its points would not fit
            (4414008, &LIMIT),
            // the clearing of the track's "in use" mark becomes a 4-byte no-op
            (2674847, &[0x0F, 0x1F, 0x40, 0x00]),
            // the start of the removal from the index (a read and a compare) becomes a jump to where the removal ends
            (2674860, &[0xE9, 0x04, 0x01, 0x00, 0x00]),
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
            // the points of a mark are added to those already there and tested against the limit; over it, the mark is left out
            (4414004, "03 C8 81 F9 00 08 00 00 0F 87 4B 03 00 00"),
            // the buffer is made with its size in bytes, then its capacity and the 36 bytes of a point are noted
            (
                5944058,
                "6A 00 68 00 20 01 00 50 8B 41 68 FF D0 85 C0 74 01 CC 8B 4C 24 14 C7 46 0C 00 08 00 00 C7 46 10 24 00 00 00",
            ),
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
            if !game.write(image.wrapping_add(*site), now) {
                return Err(if i == 0 {
                    "the bytes could not be written, nothing was changed".into()
                } else {
                    format!(
                        "the bytes of write {} could not be written; those before it are in place and harmless",
                        i + 1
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
    use crate::game::h;

    fn game() -> FakeGame {
        let mut memory = vec![0; 6_000_000];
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
        assert_eq!(5, known.writes.len());
        let (nop_site, nop) = known.writes[3];
        let (jump_site, bytes) = known.writes[4];
        // the no-op covers the whole "and dword [esi+8], -2" a check starts with, and nothing after it
        assert_eq!(h("83 66 08 FE"), check(nop_site)[..4]);
        assert_eq!(h("0F 1F 40 00"), nop);
        // the jump covers the read and the compare (3 + 2 bytes), so the removal's first exit after them stays whole
        let removal = check(jump_site);
        assert_eq!(h("8B 4E 04 3B CB"), removal[..5]);
        assert_eq!((233, 5), (bytes[0], bytes.len()));
        let target = (jump_site as i32 + 5 + i32_at(bytes, 1)) as u32;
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
    fn the_buffer_its_capacity_and_the_test_get_the_same_limit_the_test_last() {
        let known = LostTrack::KNOWN;
        let u32_at = |b: &[u8], at: usize| u32::from_le_bytes(b[at..at + 4].try_into().unwrap());
        let made = check(5944058);
        let tested = check(4414004);
        let point = u32_at(&made, made.len() - 4);
        // each write covers exactly the whole number it replaces: the buffer's size, its capacity, the test's limit
        assert_eq!(
            [2048 * point, 2048, 2048],
            [
                u32_at(&made, (known.writes[0].0 - 5944058) as usize),
                u32_at(&made, (known.writes[1].0 - 5944058) as usize),
                u32_at(&tested, (known.writes[2].0 - 4414004) as usize),
            ]
        );
        let now: Vec<u32> = known.writes[..3].iter().map(|w| u32_at(w.1, 0)).collect();
        assert_eq!(vec![now[2] * point, now[2], now[2]], now);
        assert!(known.writes[..3].iter().all(|w| w.1.len() == 4));
    }

    #[test]
    fn on_the_expected_bytes_only_the_writes_change_in_their_order() {
        let known = LostTrack::KNOWN;
        let mut game = game();
        let before = game.memory.clone();
        assert_eq!(Ok(()), known.apply(&mut game));
        assert_eq!(
            known
                .writes
                .iter()
                .map(|(s, n)| (IMAGE + s, n.to_vec()))
                .collect::<Vec<_>>(),
            game.writes
        );
        for i in 0..before.len() {
            let changed = known
                .writes
                .iter()
                .any(|(s, n)| (*s as usize..*s as usize + n.len()).contains(&i));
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
        let mut unknown = FakeGame::new(0, vec![0; 6_000_000]);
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
        assert_eq!(5, game.writes.len());
        assert_eq!(memory, game.memory);

        let mut refused = self::game();
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the bytes could not be written, nothing was changed".to_string()),
            LostTrack::KNOWN.apply(&mut refused)
        );
        assert_eq!(self::game().memory, refused.memory);

        // a refused later write leaves exactly those before it
        for allowed in 1..LostTrack::KNOWN.writes.len() {
            let mut part = self::game();
            part.writes_allowed = allowed;
            assert_eq!(
                Err(format!(
                    "the bytes of write {} could not be written; those before it are in place and harmless",
                    allowed + 1
                )),
                LostTrack::KNOWN.apply(&mut part)
            );
            let mut expected = self::game().memory;
            for (site, now) in &LostTrack::KNOWN.writes[..allowed] {
                expected[*site as usize..*site as usize + now.len()].copy_from_slice(now);
            }
            assert_eq!(expected, part.memory);
        }
    }
}
