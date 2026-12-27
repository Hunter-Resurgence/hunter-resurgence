use crate::game::{Game, Outcome, check_all};

/// The game opens every archive, its own and those of the content folder, and every loose file it streams in one place, unbuffered, and reads them in steps of 2048 bytes. Windows refuses an
/// unbuffered read that does not start and end on a sector of the drive, so on a drive with 4096-byte sectors most reads fail at once. The game then waits for itself: it freezes at every start.
/// This opens the files buffered, where a read may start and end anywhere; the reads stay asynchronous and return the same bytes, also at the end of a file. What the game opens elsewhere
/// (settings, saves, sounds that play from a file, the in-game pages) is buffered already.
#[derive(Debug, Clone, Copy)]
pub struct FileBuffering {
    /// The offset of the highest byte of the flags the file is opened with.
    pub flags: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// The highest byte of the flags: asynchronous (0x40) and, before the fix, unbuffered (0x20).
const BUFFERED: u8 = 0x40;

impl FileBuffering {
    pub const KNOWN: Self = Self {
        flags: 6_970_604,
        checks: &[
            // the only call that opens a file for these reads, from the choice of the name to the check of the result
            (
                6_970_584,
                "83 7C 24 3C 10 8B 44 24 28 73 04 8D 44 24 28 57 68 00 00 00 60 6A 03 57 6A 01 68 00 00 00 80 50 FF 15 @9806040 89 45 3C 83 F8 FF",
            ),
        ],
    };

    /// Checks the call, then writes one byte.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        if !game.write(image.wrapping_add(self.flags), &[BUFFERED]) {
            return Err("the byte could not be written, nothing was changed".into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::expect;

    const KNOWN: FileBuffering = FileBuffering::KNOWN;

    fn game() -> FakeGame {
        let (at, expected) = KNOWN.checks[0];
        let call = expect(expected, IMAGE);
        let mut memory = vec![0; at as usize + call.len()];
        memory[at as usize..].copy_from_slice(&call);
        FakeGame::new(IMAGE, memory)
    }

    /// The operand of the `push` that hands over the flags.
    fn flags(game: &FakeGame) -> u32 {
        let end = KNOWN.flags as usize + 1;
        assert_eq!(0x68, game.memory[end - 5]);
        u32::from_le_bytes(game.memory[end - 4..end].try_into().unwrap())
    }

    #[test]
    fn the_files_are_opened_asynchronous_as_before_but_no_longer_unbuffered() {
        let mut game = game();
        let before = game.memory.clone();
        assert_eq!(0x6000_0000, flags(&game));
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        assert_eq!(0x4000_0000, flags(&game));
        let changed = (0..before.len()).filter(|&i| before[i] != game.memory[i]);
        assert_eq!(vec![KNOWN.flags as usize], changed.collect::<Vec<_>>());
    }

    #[test]
    fn another_byte_anywhere_in_the_call_a_second_application_and_a_refused_write_change_nothing() {
        let (at, expected) = KNOWN.checks[0];
        for i in 0..expect(expected, IMAGE).len() {
            let mut game = game();
            game.memory[at as usize + i] ^= 1;
            assert_eq!(
                Err("check 1 holds other values".to_string()),
                KNOWN.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }

        let mut twice = game();
        assert_eq!(Ok(()), KNOWN.apply(&mut twice));
        assert_eq!(
            Err("check 1 holds other values".to_string()),
            KNOWN.apply(&mut twice)
        );
        assert_eq!(1, twice.writes.len());

        let mut refused = game();
        refused.writes_allowed = 0;
        assert!(KNOWN.apply(&mut refused).is_err());
        assert_eq!(0x6000_0000, flags(&refused));
        assert!(KNOWN.apply(&mut FakeGame::new(0, Vec::new())).is_err());
    }
}
