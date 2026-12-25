use crate::game::{Game, Outcome, check_all, h};

/// In a multiplayer game a game puts a connection on its "dropped" list when a ping is not answered within a limit, and takes it off again when the late answer arrives. The limit is one value for all
/// connections, rewritten for each in turn (5 s, or 18 s for a player who is loading), and the late answer is judged with whatever was written last: while somebody loads, a player whose answer took
/// more than 5 s is put on the list and then not taken off, so the host removes him from the hunt a moment later although he is there and plays on, unseen by the others. The comparison of the answer's
/// time with that limit is replaced by the question it stands for: is this connection marked as on the list. Every answer of a marked connection now runs the game's own "connection regained" path, and
/// an answer of an unmarked one does not. The registers the removed instructions set are not read after them on either path.
/// Every value is checked before anything is written; on any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct LatePong {
    /// The offset of the sixteen bytes: the clock's call, the subtraction, the comparison with the shared limit and its jump.
    pub site: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl LatePong {
    pub const KNOWN: Self = Self {
        site: 6181615,
        checks: &[
            // the whole handling of an answer to a ping, from the sender's number to its return, the site in it
            (
                6181578,
                "56 E8 E0 28 20 00 83 C4 04 8D 4C 24 10 8B E8 51 8D 8F 44 02 00 00 8D 44 24 18 89 6C 24 14 E8 63 9A 09 00 8B 18 E8 EC 2A 20 00 2B 43 10 3B 87 54 02 00 00 76 22 8B D5 E8 CA 06 00 00 8B 17 8B 42 5C 55 8B CF FF D0 83 3D @14143700 02 75 08 57 8B CE E8 4F 01 00 00 C7 43 10 00 00 00 00 C6 43 14 00 5F 5D 5B 8B 4C 24 38 33 CC E8 1F 4B 22 00 83 C4 3C C2 04 00",
            ),
            // the monitor: a connection is marked exactly when it is put on the list
            (
                6181280,
                "2B 5D 10 80 7D 14 00 75 72 8B 86 54 02 00 00 3B D8 76 68 50 53 68 @11053168 E8 B1 DC FF FF 83 C4 0C 80 BC 24 0C 01 00 00 00 74 1C 83 3D @14143700 02 8B 16 8B CE 75 08 8B 42 40 57 FF D0 EB 3A 8B 42 44 FF D0 EB 33 57 68 @11053368 89 7C 24 28 E8 79 DC FF FF 83 C4 08 8D BE 58 02 00 00 8D 44 24 20 E8 E7 08 CE FF 8B 16 8B 44 24 14 8B 52 58 50 8B CE FF D2 C6 45 14 01",
            ),
            // taking a connection off the list reads its number and the manager only, none of the registers the site set
            (
                6183376,
                "8B 87 5C 02 00 00 2B 87 58 02 00 00 56 C1 F8 02 33 F6 85 C0 74 51 8B 8F 58 02 00 00 8D 64 24 00 39 11 74 0A 46 83 C1 04 3B F0 72 F4 5E C3 52 68 @11053392 E8 67 D4 FF FF 8B 87 58 02 00 00 8B 97 5C 02 00 00 8D 04 B0 8D 48 04 2B D1 C1 FA 02 03 D2 03 D2 52 51 50 FF 15 @9806748 83 C4 14 83 87 5C 02 00 00 FC 5E C3",
            ),
        ],
    };

    /// The sixteen bytes before: the clock, the subtraction of the first unanswered ping's time, the comparison with the shared limit, "not above: was never dropped".
    pub const WAS: &'static str = "E8 EC 2A 20 00 2B 43 10 3B 87 54 02 00 00 76 22";
    /// After: the connection's mark compared with zero, "zero: was never dropped", and nops.
    pub const NOW: &'static str = "80 7B 14 00 74 2C 90 90 90 90 90 90 90 90 90 90";

    /// Checks every place, then writes the sixteen bytes; nothing is written unless every check passed.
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
    use crate::game::expect;
    use iced_x86::{Decoder, DecoderOptions, Mnemonic, Register};

    const KNOWN: LatePong = LatePong::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 6_200_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn an_unmarked_connection_jumps_where_the_games_own_jump_went() {
        let (start, pong) = (KNOWN.checks[0].0, expect(KNOWN.checks[0].1, IMAGE));
        let site = (KNOWN.site - start) as usize;
        let (was, now) = (h(LatePong::WAS), h(LatePong::NOW));
        assert_eq!(was, pong[site..site + was.len()]);
        assert_eq!(was.len(), now.len());
        // the game's jump is the last instruction replaced: two bytes, relative to the site's end
        let not_dropped = KNOWN.site + 16 + u32::from(was[15]);
        let mut decoder = Decoder::with_ip(32, &now, u64::from(KNOWN.site), DecoderOptions::NONE);
        let compare = decoder.decode();
        assert_eq!(Mnemonic::Cmp, compare.mnemonic());
        assert_eq!(Register::EBX, compare.memory_base());
        assert_eq!(20, compare.memory_displacement32());
        assert_eq!(0, compare.immediate8());
        let jump = decoder.decode();
        assert_eq!(Mnemonic::Je, jump.mnemonic());
        assert_eq!(not_dropped, jump.near_branch32());
        while decoder.can_decode() {
            assert_eq!(Mnemonic::Nop, decoder.decode().mnemonic());
        }
        // where an answer that was not dropped goes on: the connection's time and mark are zeroed
        let at = (not_dropped - start) as usize;
        assert_eq!(h("C7 43 10 00 00 00 00 C6 43 14 00"), pong[at..at + 11]);
    }

    #[test]
    fn on_the_expected_bytes_only_the_sixteen_bytes_change() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(vec![(image + KNOWN.site, h(LatePong::NOW))], game.writes);
            assert_eq!(0, game.allocated);
            let site = KNOWN.site as usize;
            for (i, b) in before.iter().enumerate() {
                if i < site || i >= site + 16 {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn the_sixteen_bytes_written_are_the_literal_ones_at_the_literal_place() {
        for image in [4_194_304u32, 134_217_728] {
            let mut game = game(image);
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            let now = vec![
                0x80, 0x7B, 0x14, 0x00, 0x74, 0x2C, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90,
                0x90, 0x90,
            ];
            assert_eq!(vec![(image + 6_181_615, now)], game.writes);
        }
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        let mut game = game(IMAGE);
        for (n, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for i in *at as usize..*at as usize + expect(expected, IMAGE).len() {
                game.memory[i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    KNOWN.apply(&mut game)
                );
                game.memory[i] ^= 1;
            }
        }
        assert!(game.writes.is_empty());
    }

    #[test]
    fn an_unreadable_image_an_unknown_one_and_a_failed_write_are_reported() {
        let mut short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            KNOWN.apply(&mut short)
        );
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unknown)
        );
        assert!(short.writes.is_empty() && unknown.writes.is_empty());
        let mut refused = game(IMAGE);
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the bytes could not be written".into()),
            KNOWN.apply(&mut refused)
        );
    }
}
