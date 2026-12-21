use crate::game::{Game, Outcome, check_all, h};

/// Each time a player enters or leaves a trophy lodge, every game walks the list of players to choose which ones it shows. A player farther away than the animal spawn distance is hidden and the walk then stops,
/// so every player after him keeps the visibility he had before: a player still out in the reserve who joined first kept two players in the lodge from seeing each other. The walk's count also leaves out leaving players
/// while it walks the list from the start, so while someone leaves the last player is skipped. The far case's end (32 bytes in place) now hides that player and goes on with the next one, and two small steps make the walk
/// count every player and skip a leaving one inside the loop. Every value is checked before anything is written; the first write alone fixes the early stop and every later one adds to it.
pub struct LodgeVisibility {
    /// The bytes written, in order: the offset from the image base and the new bytes as hex (each one lies inside a check). Only relative jumps within the exe, so they do not depend on the image base.
    pub writes: &'static [(u32, &'static str)],
    pub checks: &'static [(u32, &'static str)],
}

impl LodgeVisibility {
    pub const KNOWN: Self = Self {
        writes: &[
            // the far case: the player's object, "hidden" as the argument of the call at the shared end, a jump to that end (where the loop goes on); then, entered from the walk's jump only: skip a leaving player, the read that jump replaced, a jump back
            (
                1887936,
                "8B 3F C7 44 24 18 00 00 00 00 EB C3 80 B9 68 1A 00 00 00 75 DA 8B 91 00 1A 00 00 E9 F1 FE FF FF",
            ),
            // the walk: the read of the player's id (six bytes) becomes a jump into the routine above, which skips a leaving player, does that read and jumps back (and a nop)
            (1887691, "E9 FC 00 00 00 90"),
            // the count: the jump over the step that counts a player becomes two nops, so every player is counted
            (1887641, "90 90"),
        ],
        checks: &[
            // the start of the function
            (1887568, "51 A1"),
            (1887574, "53 55 8B 6C 24 10 56 57 85 C0"),
            // the count of players that are not leaving, then the end of the count and the start of the walk
            (
                1887632,
                "8B 3A 80 BF 68 1A 00 00 00 75 01 46 8B 78 5C 2B 78 58 41 C1 FF 03 83 C2 08 3B CF 72 E3 89 74 24 10 33 DB 85 F6 0F 84 FD 00 00 00 EB 03",
            ),
            // the walk: the player at the index, his id (replaced by the jump), the comparison with the local player's
            (
                1887680,
                "E8 3B 0E EB FF 8B 40 58 8B 0C D8 8B 91 00 1A 00 00 8D 3C D8 3B 95 00 1A 00 00 0F 84 CF 00 00 00",
            ),
            // the jump to the far case, then the near case's start
            (1887770, "0F 87 A0 00 00 00 8B 3F F6 87 D8 19 00 00 02"),
            // where the near case stores the argument of the call at the shared end
            (1887819, "88 44 24 18"),
            // the shared end: the call that sets the visibility, then the loop's count, increment and jump back
            (
                1887887,
                "8B 8F F4 15 00 00 8B 91 B4 00 00 00 8B 44 24 18 8B 52 14 81 C1 B4 00 00 00 50 FF D2 8B 74 24 10 43 3B DE 0F 82 08 FF FF FF",
            ),
            // the far case that is replaced (40 bytes, the last 8 stay behind the new jump)
            (
                1887936,
                "8B 07 8B 88 F4 15 00 00 8B 91 B4 00 00 00 5F 5E 81 C1 B4 00 00 00 5D 5B 83 C4 04 C7 44 24 04 00 00 00 00 8B 42 14 FF E0",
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
            if !game.write(image.wrapping_add(*site), &h(now)) {
                return Err(if i == 0 {
                    "the bytes could not be written, nothing was changed".into()
                } else {
                    format!(
                        "the bytes of write {} could not be written; the {i} before it {} in place",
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
        for (at, expected) in LodgeVisibility::KNOWN.checks {
            let b = h(expected);
            memory[*at as usize..*at as usize + b.len()].copy_from_slice(&b);
        }
        FakeGame::new(IMAGE, memory)
    }

    fn i32_at(b: &[u8], at: usize) -> i32 {
        i32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn containing(site: u32) -> (u32, Vec<u8>) {
        let c = LodgeVisibility::KNOWN
            .checks
            .iter()
            .filter(|c| c.0 <= site && site < c.0 + h(c.1).len() as u32)
            .collect::<Vec<_>>();
        assert_eq!(1, c.len());
        (c[0].0, h(c[0].1))
    }

    #[test]
    fn the_new_code_goes_on_with_the_next_player_and_the_old_codes_landing_places() {
        let known = LodgeVisibility::KNOWN;
        assert_eq!(3, known.writes.len());
        let (far, far_now) = (known.writes[0].0 as i32, h(known.writes[0].1));
        let (head, head_now) = (known.writes[1].0, h(known.writes[1].1));
        let (count, count_now) = (known.writes[2].0, h(known.writes[2].1));
        assert_eq!(32, far_now.len());
        fn check(f: impl Fn(&str) -> bool) -> (u32, Vec<u8>) {
            let c = LodgeVisibility::KNOWN
                .checks
                .iter()
                .filter(|c| f(c.1))
                .collect::<Vec<_>>();
            assert_eq!(1, c.len());
            (c[0].0, h(c[0].1))
        }

        let near_start = check(|e| e.starts_with("0F 87") && e.len() == 44).1;
        assert_eq!(near_start[6..8], far_now[..2]);
        let near_store = check(|e| e == "88 44 24 18").1;
        assert_eq!(0xC7, far_now[2]);
        assert_eq!(near_store[1..4], far_now[3..6]);
        assert_eq!([0u8; 4], far_now[6..10]);
        let shared = check(|e| e.starts_with("8B 8F")).0 as i32;
        assert_eq!(0xEB, far_now[10]);
        assert_eq!(shared, far + 12 + far_now[11] as i8 as i32);

        let (walk_at, walk) = containing(head);
        let (counting_at, counting) = containing(count);
        let at = (count - counting_at) as usize;
        assert_eq!([0x80, 0xB9], far_now[12..14]);
        assert_eq!(counting[at - 5..at - 1], far_now[14..18]);
        assert_eq!(0, far_now[18]);
        let equal_jump = (walk_at + walk.len() as u32 - 6) as i32;
        assert_eq!(0x75, far_now[19]);
        assert_eq!(
            equal_jump + 6 + i32_at(&walk, walk.len() - 4),
            far + 21 + far_now[20] as i8 as i32
        );
        let head_in_walk = (head - walk_at) as usize;
        assert_eq!(walk[head_in_walk..head_in_walk + 6], far_now[21..27]);
        assert_eq!(0xE9, far_now[27]);
        assert_eq!(head as i32 + 6, far + 32 + i32_at(&far_now, 28));

        assert_eq!(6, head_now.len());
        assert_eq!(0xE9, head_now[0]);
        assert_eq!(far + 12, head as i32 + 5 + i32_at(&head_now, 1));
        assert_eq!(0x90, head_now[5]);

        assert_eq!([0x75, 0x01], counting[at..at + 2]);
        assert_eq!(vec![0x90, 0x90], count_now);
    }

    #[test]
    fn on_the_expected_bytes_only_the_three_writes_change_the_far_case_first() {
        let known = LodgeVisibility::KNOWN;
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
        for (site, now) in known.writes {
            assert!(
                known
                    .checks
                    .iter()
                    .any(|c| c.0 <= *site
                        && *site + h(now).len() as u32 <= c.0 + h(c.1).len() as u32)
            );
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (n, (at, expected)) in LodgeVisibility::KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game();
                let i = *at as usize + if last { h(expected).len() - 1 } else { 0 };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    LodgeVisibility::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        // the checks lie in rising order, so an image that ends inside check n reads every check before it
        for (n, (at, expected)) in LodgeVisibility::KNOWN.checks.iter().enumerate() {
            let mut game = game();
            game.memory.truncate(*at as usize + h(expected).len() - 1);
            assert_eq!(
                Err(format!("check {} could not be read", n + 1)),
                LodgeVisibility::KNOWN.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut unknown = FakeGame::new(0, vec![0; 3_600_000]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            LodgeVisibility::KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn a_second_application_and_a_failed_write_change_nothing_more() {
        let known = LodgeVisibility::KNOWN;
        let mut game = game();
        assert_eq!(Ok(()), known.apply(&mut game));
        let memory = game.memory.clone();
        assert_eq!(
            Err("check 3 holds other values".to_string()),
            known.apply(&mut game)
        );
        assert_eq!(3, game.writes.len());
        assert_eq!(memory, game.memory);

        let mut refused = self::game();
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the bytes could not be written, nothing was changed".to_string()),
            known.apply(&mut refused)
        );
        assert!(refused.writes.is_empty());
        for (allowed, tail) in [
            (1, "the 1 before it is in place"),
            (2, "the 2 before it are in place"),
        ] {
            let mut half = self::game();
            half.writes_allowed = allowed;
            assert_eq!(
                Err(format!(
                    "the bytes of write {} could not be written; {tail}",
                    allowed + 1
                )),
                known.apply(&mut half)
            );
            for (site, now) in &known.writes[..allowed] {
                let now = h(now);
                assert_eq!(now, half.memory[*site as usize..*site as usize + now.len()]);
            }
        }
    }

    #[test]
    fn it_touches_no_place_of_the_other_lodge_patches() {
        use crate::patches::{lodge_far::LodgeFar, lodge_flag::LodgeFlag};
        let others: Vec<(u32, u32)> = LodgeFlag::KNOWN
            .checks
            .iter()
            .chain(LodgeFar::KNOWN.checks)
            .map(|c| (c.0, c.0 + h(c.1).len() as u32))
            .collect();
        for (at, expected) in LodgeVisibility::KNOWN.checks {
            let end = at + h(expected).len() as u32;
            assert!(!others.iter().any(|o| *at < o.1 && o.0 < end));
        }
    }
}
