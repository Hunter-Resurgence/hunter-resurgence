use crate::game::{Game, Outcome, check_all, h, rel};

/// The game keeps a list of the questions it has sent to the host. On an answer it found the question, ran the action that waited for it and only then removed the question, with the place it had taken before the
/// action ran. An action that asks the host something new can make the list move; the removal then copied from the old place towards an end it never met, overwriting the memory in between until the game crashed.
/// The same bytes are rewritten in place to remove the question first and run the action after, with the same two values (the question's number and the host's yes or no). The action is read from the question
/// before the removal; nothing of the question is used after it. Both functions are checked before anything is written; on any other exe or any other value nothing is written.
/// The list also holds a host's and a single player's own questions (before entering a stand or lodge, confirming a kill), so every kind of hunt could crash. Removing first is safe: no action reads the list.
#[derive(Debug, Clone, Copy)]
pub struct HostAnswer {
    /// The offset of the first instruction after the question was found; the rewritten bytes start here and keep the length.
    pub site: u32,
    /// The offset of the game's move of the later questions one place down (destination in `eax`, the first in an argument, the end in `edx`; `esi` and `edi` kept).
    pub shift: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl HostAnswer {
    pub const KNOWN: Self = Self {
        site: 1384088,
        shift: 2091408,
        checks: &[
            // the whole handling of an answer: the search, the action's call, the removal and both returns
            (
                1384064,
                "56 8B 37 3B 77 04 74 42 39 06 74 0C 83 C6 2C 3B 77 04 75 F4 5E C2 04 00 \
                 83 7C 24 08 00 8B 4E 28 8B 11 53 0F 95 C3 0F B6 DB 53 50 8B 02 FF D0 \
                 8B 4C 24 0C 51 8D 56 2C 52 8B 57 04 8B C6 E8 CE CA 0A 00 83 C4 08 83 47 04 D4 5B 5E C2 04 00",
            ),
            // the whole move of the later questions: the rewritten bytes rely on the registers it takes and keeps
            (
                2091408,
                "8B 4C 24 04 3B CA 74 49 56 8D A4 24 00 00 00 00 F3 0F 7E 01 66 0F D6 00 F3 0F 7E 41 08 66 0F D6 40 08 F3 0F 7E 41 10 66 0F D6 40 10 F3 0F 7E 41 18 66 0F D6 40 18 F3 0F 7E 41 20 66 0F D6 40 20 8B 71 28 89 70 28 83 C1 2C 83 C0 2C 3B CA 75 C0 5E C3",
            ),
        ],
    };

    /// The size of the rewritten bytes.
    pub const SIZE: usize = 50;

    /// The rewritten bytes. They are relative only, so they are the same at any base.
    pub fn code(&self) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // the action's object, read while the question is there; the question's number, once to keep and once as the move's unused argument
        c.extend(h("53 8B5E28 50 50"));
        // the move: the first later question as argument, the end in edx, the found place in eax
        c.extend(h("8D562C 52 8B5704 8BC6 E8"));
        c.extend(rel(self.site + c.len() as u32 - 1, 5, self.shift));
        // one question less; the question's number back; the host's flag as 0 or 1
        c.extend(h("83C408 834704D4 58 33D2 3954240C 0F95C2"));
        // the action with the same two arguments, then the replaced pop
        c.extend(h("52 50 8BCB 8B11 FF12 5B"));
        c.resize(Self::SIZE, 0x90);
        c
    }

    /// Checks both functions, then rewrites the bytes in one write; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        if game.write(image.wrapping_add(self.site), &self.code()) {
            Ok(())
        } else {
            Err("the handling of an answer could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::expect;
    use iced_x86::{Decoder, DecoderOptions, Formatter, IntelFormatter};

    const KNOWN: HostAnswer = HostAnswer::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 2_100_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    /// The whole rewritten range: remove the question, then run its action.
    const NEW: &str = "53 8B5E28 50 50 8D562C 52 8B5704 8BC6 E8E4CA0A00 83C408 834704D4 58 33D2 3954240C 0F95C2 52 50 8BCB 8B11 FF12 5B 90909090";

    #[test]
    fn the_new_bytes_remove_the_question_first_and_then_run_the_action_with_its_number_and_flag() {
        let code = KNOWN.code();
        assert_eq!(h(NEW), code);
        let mut decoder = Decoder::with_ip(
            32,
            &code,
            u64::from(IMAGE + KNOWN.site),
            DecoderOptions::NONE,
        );
        let mut formatter = IntelFormatter::new();
        let mut text = vec![];
        let mut calls = vec![];
        while decoder.can_decode() {
            let i = decoder.decode();
            assert!(!i.is_invalid());
            let mut s = String::new();
            formatter.format(&i, &mut s);
            if s.starts_with("call") {
                calls.push((text.len(), i.near_branch32()));
            }
            text.push(s);
        }
        // the move's call before the action's call (through the object's table: no fixed target)
        assert_eq!(2, calls.len());
        assert_eq!(IMAGE + 0x1F_E990, calls[0].1);
        assert_eq!("call dword ptr [edx]", text[calls[1].0]);
        assert!(calls[0].0 < calls[1].0);
    }

    #[test]
    fn on_the_expected_bytes_only_the_site_is_written_in_one_write_at_any_base() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(vec![(image + 0x15_1E98, h(NEW))], game.writes);
            assert_eq!(0, game.allocated);
            let site = KNOWN.site as usize;
            for (i, b) in before.iter().enumerate() {
                if i < site || i >= site + HostAnswer::SIZE {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn the_rewritten_range_runs_from_the_found_question_to_the_return() {
        let (start, all) = (KNOWN.checks[0].0, expect(KNOWN.checks[0].1, IMAGE));
        let at = (KNOWN.site - start) as usize;
        // the game's jump for a found question (je, 8 bytes in) lands on the site
        assert_eq!(0x74, all[10]);
        assert_eq!(KNOWN.site, start + 12 + u32::from(all[11]));
        // what follows the rewritten bytes is the pop of esi and the return
        assert_eq!(h("5E C20400"), all[at + HostAnswer::SIZE..].to_vec());
        // the game's own call of the move goes to the checked function
        let call = all.len() - 4 - 8 - 5;
        assert_eq!(0xE8, all[call]);
        assert_eq!(
            KNOWN.shift,
            (start + call as u32 + 5).wrapping_add(u32::from_le_bytes(
                all[call + 1..call + 5].try_into().unwrap()
            ))
        );
        assert_eq!(KNOWN.shift, KNOWN.checks[1].0);
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing_at_all() {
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
    fn another_exe_and_an_unreadable_image_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; 2_100_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            KNOWN.apply(&mut other)
        );
        let mut unread = game(IMAGE);
        unread.image = 0;
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unread)
        );
        assert!(other.writes.is_empty() && unread.writes.is_empty());
    }
}
