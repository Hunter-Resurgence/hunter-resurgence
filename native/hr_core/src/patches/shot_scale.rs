use crate::game::{Game, Outcome, check_all, d};

/// Pictures the game takes of its screen during a hunt could come out black when the game's window was smaller than its resolution: the game copies the frame into a texture the size of the window
/// and then into a surface of the graphics file's size, and Direct3D refuses that copy when the sizes differ. The one address the game loads the texture's size from is changed from the window's current size
/// to the graphics file's width and height, so the texture has the size the surface was made at. Every value is checked before anything is written.
/// Seen with a window the screen cannot fit (1920x1071 for a file of 1920x1080) or a maximised one, with DXVK too. The surface is made once at the start, so a resolution changed in the game still gives two sizes.
/// Trophy shots come from the same texture, so in a window of another shape they are scaled to the file's size; a file larger than the window costs more graphics memory.
#[derive(Debug, Clone, Copy)]
pub struct ShotScale {
    /// Offset of the 4 bytes to change: the address of the window size, in the instruction that loads the texture's size.
    pub site: u32,
    /// Offset of the graphics file's width, followed by its height; the address that replaces the window size's.
    pub source: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl ShotScale {
    pub const KNOWN: Self = Self {
        site: 5851117,
        source: 15825760,
        checks: &[
            // the start of the function that makes the screenshot texture: the load of the window's width and height as a pair (the address to change), then the next load
            (
                5851104,
                "55 8B EC 83 E4 F8 83 EC 2C F3 0F 7E 05 @14143608 A1 @14143640",
            ),
            // the pair is kept on the stack and used as the texture's width and height in the call that creates it
            (
                5851126,
                "53 8B 5D 08 8B 8B 88 02 00 00 56 57 89 4C 24 10 33 FF 57 8D 4C 24 10 51 57 6A 15 66 0F D6 44 24 24 8B 4C 24 28 F3 0F 7E 05 @14143616 6A 01 6A 01 51 8B 4C 24 30 89 44 24 50 A1 @14213432 66 0F D6 44 24 38 F3 0F 7E 05 @14143624 89 7C 24 28 8B 10 8B 52 5C 51 66 0F D6 44 24 44 F3 0F 7E 05 @14143632 50 66 0F D6 44 24 50 FF D2",
            ),
            // the object that makes the surface keeps the file's height, then its width, and the height is the next four bytes after the width
            (3475877, "8B 15 @15825764 89 56 48 A1 @15825760 89 46 44"),
            // the creation of that surface, at the width and height the object kept
            (
                3476672,
                "A1 @14213432 56 8B F1 8B 08 6A 00 8D 56 3C 52 8B 56 44 6A 02 6A 15 52 8B 56 40 52 50 8B 81 90 00 00 00 FF D0",
            ),
            // the arguments of the scaling copy of the frame into the texture, through its call: the whole frame, no source rectangle
            (5851306, "8B 54 24 10 6A 00 33 C9 89 73 54 E8 16 C3 FF FF"),
        ],
    };

    /// Checks every place, then writes the address; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        if game.write(
            image.wrapping_add(self.site),
            &d(image.wrapping_add(self.source)),
        ) {
            Ok(())
        } else {
            Err("the address could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::{expect, h};

    const KNOWN: ShotScale = ShotScale::KNOWN;
    const IMAGE_SIZE: usize = 11_000_000;

    // the @N operands of a check (offsets from the image base)
    fn operands(expected: &str) -> Vec<u32> {
        expected
            .split(' ')
            .filter_map(|t| t.strip_prefix('@'))
            .map(|n| n.parse().unwrap())
            .collect()
    }

    fn u32_at(bytes: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap())
    }

    // an image built from the real checks (the exe's size is past the last one)
    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let bytes = expect(expected, image);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_site_is_the_window_size_address_of_the_load_and_the_new_address_is_the_file_size_the_surface_is_made_from()
     {
        // the site is the 4-byte address of the first check's 8-byte load (the opcode before it), and that address is the one the check holds there
        let (at, expected) = KNOWN.checks[0];
        let first = expect(expected, IMAGE);
        assert_eq!(h("F3 0F 7E 05"), first[9..13]);
        assert_eq!(KNOWN.site, at + 13);
        assert_eq!(IMAGE + operands(expected)[0], u32_at(&first, 13));
        // the loaded pair is stored on the stack as the texture's width, then its height is read from the next slot, and the second check goes on to the call
        let rest = expect(KNOWN.checks[1].1, IMAGE);
        assert_eq!(KNOWN.checks[0].0 + first.len() as u32, KNOWN.checks[1].0);
        let store = h("66 0F D6 44 24 24");
        let i = rest
            .windows(store.len())
            .position(|w| w == store.as_slice())
            .unwrap();
        assert_eq!(h("66 0F D6 44 24 24 8B 4C 24 28"), rest[i..i + 10]);
        assert_eq!(h("FF D2"), rest[rest.len() - 2..]);
        // the fifth check ends with the call of the scaling copy, after pushing a null source rectangle
        let copy = expect(KNOWN.checks[4].1, IMAGE);
        assert_eq!(h("6A 00"), copy[4..6]);
        assert_eq!(0xE8, copy[11]);
        // the new address is the width the surface's object keeps, and the height is the 4 bytes after it, which the same code keeps
        let ctor = operands(KNOWN.checks[2].1);
        assert_eq!(KNOWN.source + 4, ctor[0]);
        assert_eq!(KNOWN.source, ctor[1]);
        // the surface is made from those two kept values
        assert_eq!(h("8B 56 44"), expect(KNOWN.checks[3].1, IMAGE)[16..19]);
        let kept = expect(KNOWN.checks[2].1, IMAGE);
        assert_eq!(h("89 56 48"), kept[6..9]);
        assert_eq!(h("89 46 44"), kept[kept.len() - 3..]);
    }

    #[test]
    fn on_the_expected_bytes_only_the_four_address_bytes_change() {
        // the new address follows the image
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![image + KNOWN.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(d(image + KNOWN.source).to_vec(), game.writes[0].1);
            assert_eq!(0, game.allocated);
            let site = KNOWN.site as usize;
            assert_eq!(before[..site], game.memory[..site]);
            assert_eq!(before[site + 4..], game.memory[site + 4..]);
            // the written address is the one the checked code of the surface's object loads the file's width from
            let width = u32_at(&expect(KNOWN.checks[2].1, image), 10);
            assert_eq!(width, u32_at(&game.memory, site));
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (i, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let at = *at as usize
                    + if last {
                        expect(expected, IMAGE).len() - 1
                    } else {
                        0
                    };
                game.memory[at] = game.memory[at].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", i + 1)),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        for n in 1..=KNOWN.checks.len() {
            let mut checks = KNOWN.checks.to_vec();
            checks[n - 1] = (2_000_000_000, "00 00 00 00");
            let patch = ShotScale {
                checks: Box::leak(checks.into_boxed_slice()),
                ..KNOWN
            };
            let mut game = game(IMAGE);
            assert_eq!(
                Err(format!("check {n} could not be read")),
                patch.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn a_second_application_changes_nothing_and_a_failed_write_is_reported() {
        let mut game = game(IMAGE);
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        let memory = game.memory.clone();
        assert_eq!(
            Err("check 1 holds other values".to_string()),
            KNOWN.apply(&mut game)
        );
        assert_eq!(1, game.writes.len());
        assert_eq!(memory, game.memory);

        let mut refused = self::game(IMAGE);
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the address could not be written".to_string()),
            KNOWN.apply(&mut refused)
        );
        let site = KNOWN.site as usize;
        assert_eq!(
            self::game(IMAGE).memory[site..site + 4],
            refused.memory[site..site + 4]
        );
    }
}
