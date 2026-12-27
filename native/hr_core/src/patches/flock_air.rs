use crate::game::{Game, Outcome, check_all, h};

/// Geese and ducks could drop from the sky like stones from the second day of a hunt on.
/// A bird of the flocks carries the state "in the air". At the end of the day the game puts every duck and goose back among the free birds, and those that had landed, were shot or belong to a group on the ground come back without it. The game gives it back to a bird only after a long rest on the water; a flock takes the others as they are.
/// Such a bird flies in a flock like the others, but when it turns into a real animal over the landing place, the game takes it for a standing one and it falls.
/// Every bird that joins a flock passes one function, on the host and on guests. In it the game copies the bird's direction onto itself, which does nothing; these 20 bytes give the bird the state "in the air" instead.
/// Birds on the ground and on the water are not touched: the function runs only for a bird that starts to fly with a flock.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
pub struct FlockAir {
    /// The offset of the copy without effect and the bytes that replace it.
    pub write: (u32, &'static str),
    pub checks: &'static [(u32, &'static str)],
}

impl FlockAir {
    pub const KNOWN: Self = Self {
        // ecx = the bird's animal, ecx = the animal's AI, its state = 13 (in the air), nop; the game's own bytes here change ecx too and nothing reads it after them
        write: (
            2_749_158,
            "8B 8D D0 01 00 00 8B 89 88 12 00 00 C7 41 08 0D 00 00 00 90",
        ),
        checks: &[
            // the direction is loaded and stored back in two parts (the 20 bytes from the first store on are replaced), then the start position is stored
            (
                2_749_142,
                "F3 0F 7E 85 B4 01 00 00 F3 0F 10 0D @10666088 66 0F D6 85 B4 01 00 00 8B 8D BC 01 00 00 89 8D BC 01 00 00 F3 0F 7E 07 66 0F D6 85 C0 01 00 00 0F 57 C0",
            ),
            // where the hunt's start sets the same state: the number 13, then the animal's AI and its state
            (2_553_090, "8D 5F 0D"),
            (2_553_139, "8B 80 88 12 00 00 89 58 08"),
            // where a bird becomes a real animal: the bird's animal
            (
                2_749_778,
                "8B 6C 24 0C 56 8B B5 D0 01 00 00 57 85 F6 74 66 80 BD CD 01 00 00 00",
            ),
        ],
    };

    /// Checks every place, then writes the bytes in one write; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let (at, now) = self.write;
        if !game.write(image.wrapping_add(at), &h(now)) {
            return Err("the bytes could not be written, nothing was changed".into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::expect;
    use iced_x86::{Code, Decoder, DecoderOptions, Instruction, Register};

    const KNOWN: FlockAir = FlockAir::KNOWN;
    const SIZE: usize = 2_750_000;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; SIZE];
        for (at, expected) in KNOWN.checks {
            let b = expect(expected, image);
            memory[*at as usize..][..b.len()].copy_from_slice(&b);
        }
        FakeGame::new(image, memory)
    }

    fn decode(code: &[u8]) -> Vec<Instruction> {
        Decoder::new(32, code, DecoderOptions::NONE)
            .into_iter()
            .collect()
    }

    /// The 20 bytes the fix replaces.
    fn replaced(game: &FakeGame) -> Vec<u8> {
        game.memory[KNOWN.write.0 as usize..][..h(KNOWN.write.1).len()].to_vec()
    }

    #[test]
    fn the_replaced_bytes_are_whole_instructions_that_only_store_the_direction_back() {
        let code = decode(&replaced(&game(IMAGE)));
        assert_eq!(
            vec![
                Code::Movq_xmmm64_xmm,
                Code::Mov_r32_rm32,
                Code::Mov_rm32_r32
            ],
            code.iter().map(|i| i.code()).collect::<Vec<_>>()
        );
        // the last part of the direction is read and stored at the same place
        assert_eq!(code[1].memory_base(), code[2].memory_base());
        assert_eq!(
            code[1].memory_displacement32(),
            code[2].memory_displacement32()
        );
        assert_eq!(code[1].op0_register(), code[2].op1_register());
        // the first two parts were loaded from where they are stored
        let load = &decode(&expect(KNOWN.checks[0].1, IMAGE))[0];
        assert_eq!(load.op0_register(), code[0].op1_register());
        assert_eq!(load.memory_base(), code[0].memory_base());
        assert_eq!(
            load.memory_displacement32(),
            code[0].memory_displacement32()
        );
    }

    #[test]
    fn the_new_bytes_give_the_bird_the_state_the_hunts_start_gives_and_change_only_a_register_the_game_changed_there()
     {
        let mut game = game(IMAGE);
        let old = decode(&replaced(&game));
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        let new = decode(&replaced(&game));
        assert_eq!(
            vec![
                Code::Mov_r32_rm32,
                Code::Mov_r32_rm32,
                Code::Mov_rm32_imm32,
                Code::Nopd
            ],
            new.iter().map(|i| i.code()).collect::<Vec<_>>()
        );
        let clobbered = old[1].op0_register();
        assert_eq!(clobbered, new[0].op0_register());
        assert_eq!(clobbered, new[1].op0_register());
        // the bird is in the same register as in the replaced bytes; its animal, the animal's AI and the state are where the game reads and writes them
        assert_eq!(old[1].memory_base(), new[0].memory_base());
        let real = &decode(&expect(KNOWN.checks[3].1, IMAGE))[2];
        assert_eq!(Register::ESI, real.op0_register());
        assert_eq!(real.memory_displacement32(), new[0].memory_displacement32());
        let start = decode(&expect(KNOWN.checks[2].1, IMAGE));
        assert_eq!(clobbered, new[1].memory_base());
        assert_eq!(
            start[0].memory_displacement32(),
            new[1].memory_displacement32()
        );
        assert_eq!(clobbered, new[2].memory_base());
        assert_eq!(
            start[1].memory_displacement32(),
            new[2].memory_displacement32()
        );
        let state = &decode(&expect(KNOWN.checks[1].1, IMAGE))[0];
        assert_eq!(state.memory_displacement32(), new[2].immediate32());
    }

    #[test]
    fn only_the_twenty_bytes_change_in_one_write_at_any_base() {
        for image in [IMAGE, 134_217_728, 268_435_456] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(1, game.writes.len());
            assert_eq!(0, game.allocated);
            let at = KNOWN.write.0 as usize;
            assert!((0..SIZE).all(|i| (at..at + 20).contains(&i) || before[i] == game.memory[i]));
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (n, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for i in 0..expect(expected, IMAGE).len() {
                let mut game = game(IMAGE);
                game.memory[*at as usize + i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn an_unreadable_game_a_second_application_and_a_refused_write_change_nothing() {
        let mut unknown = FakeGame::new(0, Vec::new());
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            KNOWN.apply(&mut unknown)
        );

        let mut twice = game(IMAGE);
        assert_eq!(Ok(()), KNOWN.apply(&mut twice));
        assert_eq!(
            Err("check 1 holds other values".to_string()),
            KNOWN.apply(&mut twice)
        );
        assert_eq!(1, twice.writes.len());

        let mut refused = game(IMAGE);
        let before = refused.memory.clone();
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the bytes could not be written, nothing was changed".to_string()),
            KNOWN.apply(&mut refused)
        );
        assert_eq!(before, refused.memory);
    }
}
