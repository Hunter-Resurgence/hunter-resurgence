use crate::game::{Game, Outcome, check_all, h};

/// A track lives for one hour; a drawn one that reaches its life time has its ground marks faded out. An entry of a mark that was never made (in water, too far from the camera, no free place) is empty, the loop that fades them does not test for that, and the game closed with an access violation.
/// The loop's flag test and set are replaced in place: an empty entry goes on to the next one, every other mark gets the flag set (setting a flag that is set changes nothing) and fades as before.
/// The whole function is checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct TrackFade {
    pub site: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl TrackFade {
    pub const KNOWN: Self = Self {
        site: 2515879,
        checks: &[
            // the fade-out from its start to the loop, which loads one entry into ecx
            (
                2515840,
                "F6 46 08 04 74 4B 8B 46 3C 85 C0 74 44 83 78 24 02 75 3E 8B 46 58 8B 4E 5C 2B C8 C1 F9 03 33 D2 85 C9 74 2D 8B 0C D0",
            ),
            // the replaced bytes: the mark's flags are read through the entry, the fade flag is set
            (
                2515879,
                "8A 81 1C 01 00 00 A8 04 75 08 0C 04 88 81 1C 01 00 00",
            ),
            // the rest of the loop: the fade's start value, the next entry, the return
            (
                2515897,
                "F3 0F 11 81 18 01 00 00 8B 46 58 8B 4E 5C 2B C8 42 C1 F9 03 3B D1 72 D3 C3",
            ),
        ],
    };

    /// The bytes written at the site, as many as were there: an empty entry jumps to the next one, else the flag is set in the mark, then a filler.
    pub const PATCH: &str = "85 C9 74 16 80 89 1C 01 00 00 04 0F 1F 80 00 00 00 00";

    /// Checks every place, then writes the site in one write; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        if game.write(image.wrapping_add(self.site), &h(Self::PATCH)) {
            Ok(())
        } else {
            Err("the new bytes could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 2_600_000];
        for (at, expected) in TrackFade::KNOWN.checks {
            let e = h(expected);
            memory[*at as usize..][..e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_new_bytes_replace_the_site_in_one_write_and_nothing_else() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), TrackFade::KNOWN.apply(&mut game));
            let bytes = h("85 C9 74 16 80 89 1C 01 00 00 04 0F 1F 80 00 00 00 00");
            assert_eq!(vec![(image + 2515879, bytes)], game.writes);
            assert_eq!(0, game.allocated);
            for (i, b) in before.iter().enumerate() {
                if !(2515879..2515879 + 18).contains(&i) {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn an_empty_entry_jumps_to_the_next_one_and_every_instruction_ends_at_the_loop_s_own_code() {
        let code = h(TrackFade::PATCH);
        let site = 2515879u64;
        let mut decoder =
            iced_x86::Decoder::with_ip(32, &code, site, iced_x86::DecoderOptions::NONE);
        let test = decoder.decode();
        assert_eq!(iced_x86::Mnemonic::Test, test.mnemonic());
        let skip = decoder.decode();
        assert_eq!(iced_x86::Mnemonic::Je, skip.mnemonic());
        // the next entry: the reload of the list after the fade's start value
        assert_eq!(2515897 + 8, skip.near_branch_target());
        assert_eq!(iced_x86::Mnemonic::Or, decoder.decode().mnemonic());
        assert_eq!(iced_x86::Mnemonic::Nop, decoder.decode().mnemonic());
        // a mark goes on at the store of the fade's start value
        assert_eq!(2515897, decoder.ip());
        assert_eq!(18, decoder.position());
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        for (n, (at, expected)) in TrackFade::KNOWN.checks.iter().enumerate() {
            for k in 0..h(expected).len() {
                let mut game = game(IMAGE);
                game.memory[*at as usize + k] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    TrackFade::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn another_exe_an_unreadable_image_and_a_failed_write_are_reported() {
        let mut other = FakeGame::new(IMAGE, vec![0; 2_600_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            TrackFade::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            TrackFade::KNOWN.apply(&mut unknown)
        );
        let mut no_write = game(IMAGE);
        no_write.writes_allowed = 0;
        assert_eq!(
            Err("the new bytes could not be written".into()),
            TrackFade::KNOWN.apply(&mut no_write)
        );
    }
}
