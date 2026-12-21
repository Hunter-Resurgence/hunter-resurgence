use crate::game::{Game, Outcome, d, h};

/// The game's log writer has no lock of its own: a line written by one thread while another writes or flushes the log can crash the game.
/// Wraps the writer's write and flush entries in the game's own memory lock: two small functions in a page of the game's memory take the lock,
/// call the original entry and release it, and the writer's table points at them. Nothing is written unless the table holds the known values.
pub struct LogLock {
    /// Offset from the image base of the writer's table: the cleanup, the write and the flush entries.
    pub table: u32,
    /// The cleanup entry the table holds (checked, never changed).
    pub cleanup: u32,
    /// The write entry (two arguments on the stack, the writer in ecx).
    pub write: u32,
    /// The flush entry (no argument, the writer in ecx).
    pub flush: u32,
    /// The game's memory lock, a critical section the game creates before its first log line.
    pub lock: u32,
    /// The exe's import of `EnterCriticalSection`.
    pub enter: u32,
    /// The exe's import of `LeaveCriticalSection`.
    pub leave: u32,
}

impl LogLock {
    pub const KNOWN: Self = Self {
        table: 10880620,
        cleanup: 1698912,
        write: 1700352,
        flush: 1699728,
        lock: 14214368,
        enter: 9806144,
        leave: 9806160,
    };

    /// The flush function starts this many bytes into the page, after the write function.
    pub const FLUSH_AT: u32 = 44;

    /// The two functions for an image loaded at `image`: the write one, then the flush one at `FLUSH_AT`. They use absolute addresses only, so they run at any address.
    pub fn code(&self, image: u32) -> Vec<u8> {
        let lk = d(image.wrapping_add(self.lock));
        let enter = d(image.wrapping_add(self.enter));
        let leave = d(image.wrapping_add(self.leave));
        [
            // write: push ecx, push lock, call [Enter], pop ecx; push the two arguments again; mov eax, Write; call eax
            &h("5168")[..],
            &lk,
            &h("FF15"),
            &enter,
            &h("59 FF742408 FF742408 B8"),
            &d(image.wrapping_add(self.write)),
            &h("FFD0"),
            // keep the result: push eax, push lock, call [Leave], pop eax, ret 8
            &h("5068"),
            &lk,
            &h("FF15"),
            &leave,
            &h("58 C20800"),
            // flush: push ecx, push lock, call [Enter], pop ecx, mov eax, Flush; call eax; push lock, call [Leave], ret
            &h("5168"),
            &lk,
            &h("FF15"),
            &enter,
            &h("59 B8"),
            &d(image.wrapping_add(self.flush)),
            &h("FFD0 68"),
            &lk,
            &h("FF15"),
            &leave,
            &h("C3"),
        ]
        .concat()
    }

    /// Checks the table, then writes the two functions and points the table at them.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        let table = if image == 0 {
            None
        } else {
            game.read(image.wrapping_add(self.table), 12)
        };
        let Some(table) = table else {
            return Err("the game's memory could not be read".into());
        };
        let expected = [
            d(image.wrapping_add(self.cleanup)),
            d(image.wrapping_add(self.write)),
            d(image.wrapping_add(self.flush)),
        ]
        .concat();
        if table != expected {
            return Err("the log writer's table holds other values".into());
        }
        let code = self.code(image);
        let page = game.allocate(code.len(), false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &code) {
            return Err("the lock's functions could not be written".into());
        }
        if game.write(
            image.wrapping_add(self.table).wrapping_add(4),
            &[d(page), d(page.wrapping_add(Self::FLUSH_AT))].concat(),
        ) {
            Ok(())
        } else {
            Err("the log writer's table could not be written".into())
        }
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use iced_x86::{Decoder, DecoderOptions, Instruction};

    /// A synthetic exe: the writer's table at 64 holds its three entries, the rest is zero.
    pub(crate) const SYNTHETIC: LogLock = LogLock {
        table: 64,
        cleanup: 1000,
        write: 2000,
        flush: 3000,
        lock: 4000,
        enter: 5000,
        leave: 5004,
    };

    pub(crate) fn le(values: &[u32]) -> Vec<u8> {
        values.iter().flat_map(|v| v.to_le_bytes()).collect()
    }

    pub(crate) fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; 8192];
        memory[64..76].copy_from_slice(&le(&[image + 1000, image + 2000, image + 3000]));
        FakeGame::new(image, memory)
    }

    /// Every instruction of `code` decoded at `ip` is valid and the last one ends exactly at the end.
    pub(crate) fn decodes(code: &[u8], ip: u32) {
        let mut decoder = Decoder::with_ip(32, code, ip as u64, DecoderOptions::NONE);
        let mut instruction = Instruction::default();
        while decoder.can_decode() {
            decoder.decode_out(&mut instruction);
            assert!(
                !instruction.is_invalid(),
                "invalid at {:#x}",
                instruction.ip()
            );
        }
        assert_eq!(decoder.position(), code.len());
    }

    #[test]
    fn on_the_expected_bytes_the_table_points_at_the_two_functions() {
        let mut game = game(IMAGE);
        assert_eq!(SYNTHETIC.apply(&mut game), Ok(()));
        assert_eq!(
            game.writes.iter().map(|w| w.0).collect::<Vec<_>>(),
            [PAGE, IMAGE + 68]
        );
        assert_eq!(game.writes[0].1, SYNTHETIC.code(IMAGE));
        assert_eq!(game.writes[1].1, le(&[PAGE, PAGE + LogLock::FLUSH_AT]));
        assert_eq!(
            game.at(IMAGE + 64, 12),
            le(&[IMAGE + 1000, PAGE, PAGE + 44])
        );
    }

    #[test]
    fn any_other_value_in_the_table_writes_nothing() {
        for at in [64, 68, 72] {
            let mut game = game(IMAGE);
            game.memory[at + 1] = game.memory[at + 1].wrapping_add(1);
            assert!(SYNTHETIC.apply(&mut game).is_err());
            assert!(game.writes.is_empty());
            assert_eq!(game.allocated, 0);
        }
    }

    #[test]
    fn an_unreadable_game_no_memory_or_a_failed_write_leaves_the_table() {
        let unknown_image = FakeGame::new(0, vec![0; 8192]);
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_write = game(IMAGE);
        no_write.writes_allowed = 0;
        let table_outside = LogLock {
            table: 8190,
            ..SYNTHETIC
        };
        for (patch, mut game) in [
            (&SYNTHETIC, unknown_image),
            (&SYNTHETIC, no_page),
            (&SYNTHETIC, no_write),
            (&table_outside, game(IMAGE)),
        ] {
            assert!(patch.apply(&mut game).is_err());
            assert!(game.writes.is_empty());
        }
    }

    #[test]
    fn the_functions_take_the_lock_around_the_original_entries_at_any_base() {
        assert_eq!(
            LogLock::KNOWN.code(4194304),
            h(
                "5168E0E41801FF1540A1D50059FF742408FF742408B800F25900FFD05068E0E41801FF1550A1D50058C20800\
               5168E0E41801FF1540A1D50059B890EF5900FFD068E0E41801FF1550A1D500C3"
            )
        );
        assert_eq!(
            LogLock::KNOWN.code(13959168),
            h(
                "5168E0E4AD01FF1540A16A0159FF742408FF742408B800F2EE00FFD05068E0E4AD01FF1550A16A0158C20800\
               5168E0E4AD01FF1540A16A0159B890EFEE00FFD068E0E4AD01FF1550A16A01C3"
            )
        );
        assert_eq!(
            LogLock::FLUSH_AT as usize,
            LogLock::KNOWN.code(0).len() - 32
        );
    }

    #[test]
    fn the_functions_decode_as_whole_instructions() {
        for image in [4194304, 134217728] {
            let code = LogLock::KNOWN.code(image);
            decodes(&code[..LogLock::FLUSH_AT as usize], PAGE);
            decodes(
                &code[LogLock::FLUSH_AT as usize..],
                PAGE + LogLock::FLUSH_AT,
            );
        }
    }
}
