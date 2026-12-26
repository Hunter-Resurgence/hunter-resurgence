use crate::game::{Game, Outcome, check_all, d, h};

/// An arrow that hits an animal is stuck into the bone of the body part it hit. For a body that is not one of the animal's, the lookup answers "no bone" (-1); the bullet's code tests for that, the arrow's did not, and the game closed with an access violation.
/// The call that takes the answer is pointed at a routine that, on "no bone", drops the call, empties the animal the arrow has already stored and leaves the "stick the arrow into the animal" step by the step's own way out; any other answer goes on to the game's function. The hit and its damage are handled after this step. The arrow stays where it hit and is not carried by the animal (left in the arrow, the animal would give it an invalid place at every update, as its bones were never filled in).
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// The arrow still counts as a hit and fades about a minute after the shot.
#[derive(Debug, Clone, Copy)]
pub struct ArrowBone {
    pub site: u32,
    pub target: u32,
    pub exit: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl ArrowBone {
    pub const KNOWN: Self = Self {
        site: 4200164,
        target: 5092560,
        exit: 4202172,
        checks: &[
            // the two "no movable body" tests that leave the step the same way, the bone lookup and its answer pushed
            (
                4200111,
                "83 7E 18 00 0F 84 03 08 00 00 8B 87 70 04 00 00 89 83 38 01 00 00 8B B7 BC 00 00 00 85 F6 0F 84 E9 07 00 00 8B 44 24 40 8B 48 18 8B C6 E8 8F 9D 0D 00 50 8B C6",
            ),
            // the replaced call
            (4200164, "E8 E7 9D 0D 00"),
            (4200169, "8B CF 8B 11 8B F0"),
            // the way out: the function's end
            (
                4202172,
                "8B 8C 24 58 01 00 00 64 89 0D 00 00 00 00 59 5F 5E 5B 8B 8C 24 40 01 00 00 33 CC",
            ),
            // the end of the bone lookup: -1 when the body is not found
            (5092540, "83 C8 FF 5F 5E C3"),
            // the function the call goes to, which drops one argument
            (
                5092560,
                "8B 48 48 8B 81 8C 00 00 00 8B 50 04 8B 42 18 8B 4C 24 04 83 C0 08 50 51 E8 93 15 1E 00 0F BF 40 02 83 C4 08 C2 04 00",
            ),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 27;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        // no bone: empty the arrow's stored animal (ebx is the arrow), drop the return address and the argument, jump to the way out;
        // else jump on to the game's function
        let mut c = h("837C2404FF 750F 83A33801000000 83C408 E9");
        c.extend(d(image
            .wrapping_add(self.exit)
            .wrapping_sub(page.wrapping_add(22))));
        c.extend(h("E9"));
        c.extend(d(image
            .wrapping_add(self.target)
            .wrapping_sub(page.wrapping_add(Self::SIZE as u32))));
        c
    }

    /// Checks every place, then writes the routine and points the call at it; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let page = game.allocate(Self::SIZE, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &self.code(image, page)) {
            return Err("the routine could not be written".into());
        }
        let site = image.wrapping_add(self.site);
        let mut call = h("E8");
        call.extend(d(page.wrapping_sub(site.wrapping_add(5))));
        if game.write(site, &call) {
            Ok(())
        } else {
            Err("the call to the routine could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 5_100_000];
        for (at, expected) in ArrowBone::KNOWN.checks {
            let e = h(expected);
            memory[*at as usize..][..e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_call_goes_to_the_routine_and_the_site_alone_changes() {
        for image in [IMAGE, 134217728] {
            let known = ArrowBone::KNOWN;
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + known.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(known.code(image, PAGE), game.writes[0].1);
            let call = &game.writes[1].1;
            assert_eq!(5, call.len());
            assert_eq!(232, call[0]);
            assert_eq!(PAGE, (image + known.site + 5).wrapping_add(u32_at(call, 1)));
            let site = known.site as usize;
            for (i, b) in before.iter().enumerate() {
                if !(site..site + 5).contains(&i) {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn no_bone_leaves_by_the_way_out_and_every_other_answer_goes_to_the_game_s_function() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let known = ArrowBone::KNOWN;
            let code = known.code(image, page);
            assert_eq!(ArrowBone::SIZE, code.len());
            let expected = [
                h("83 7C 24 04 FF 75 0F 83 A3 38 01 00 00 00 83 C4 08 E9"),
                d((image + 4202172).wrapping_sub(page + 22)).to_vec(),
                h("E9"),
                d((image + 5092560).wrapping_sub(page + 27)).to_vec(),
            ];
            assert_eq!(expected.concat(), code);
            let mut decoder =
                iced_x86::Decoder::with_ip(32, &code, page as u64, iced_x86::DecoderOptions::NONE);
            let test = decoder.decode();
            assert_eq!(iced_x86::Mnemonic::Cmp, test.mnemonic());
            assert_eq!(4, test.memory_displacement32());
            assert_eq!(-1, test.immediate8to32());
            let other = decoder.decode();
            assert_eq!(iced_x86::Mnemonic::Jne, other.mnemonic());
            let clear = decoder.decode();
            assert_eq!(iced_x86::Mnemonic::And, clear.mnemonic());
            assert_eq!(0, clear.immediate8to32());
            let drop = decoder.decode();
            assert_eq!(iced_x86::Mnemonic::Add, drop.mnemonic());
            assert_eq!(8, drop.immediate8to32());
            assert_eq!(
                (image + known.exit) as u64,
                decoder.decode().near_branch_target()
            );
            assert_eq!(decoder.ip(), other.near_branch_target());
            assert_eq!(
                (image + known.target) as u64,
                decoder.decode().near_branch_target()
            );
            assert_eq!(ArrowBone::SIZE, decoder.position());
        }
    }

    // the arrow has stored the animal before the lookup: the routine empties the field that store writes, through the same register
    #[test]
    fn no_bone_empties_the_field_the_game_stored_the_animal_in() {
        use iced_x86::{Decoder, DecoderOptions, MemorySize, Mnemonic, Register};
        let known = ArrowBone::KNOWN;
        let before = h(known.checks[0].1);
        let store = Decoder::with_ip(32, &before[16..22], 0, DecoderOptions::NONE).decode();
        assert_eq!(Mnemonic::Mov, store.mnemonic());
        let code = known.code(IMAGE, PAGE);
        let clear = Decoder::with_ip(32, &code[7..14], 0, DecoderOptions::NONE).decode();
        assert_eq!(Mnemonic::And, clear.mnemonic());
        assert_eq!(0, clear.immediate8to32());
        assert_eq!(MemorySize::UInt32, clear.memory_size());
        assert_eq!(Register::EBX, store.memory_base());
        assert_eq!(
            (store.memory_base(), store.memory_displacement32()),
            (clear.memory_base(), clear.memory_displacement32())
        );
    }

    #[test]
    fn the_replaced_call_s_target_and_the_game_s_own_way_out_are_where_the_checked_bytes_show_them()
    {
        let known = ArrowBone::KNOWN;
        let call = h(known.checks[1].1);
        assert_eq!(
            known.target,
            (known.site + 5).wrapping_add(u32_at(&call, 1))
        );
        // the last "no movable body" test before the lookup jumps to the way out
        let before = h(known.checks[0].1);
        let jump = 30;
        assert_eq!([15, 132], before[jump..jump + 2]);
        assert_eq!(
            known.exit,
            (known.checks[0].0 + jump as u32 + 6).wrapping_add(u32_at(&before, jump + 2))
        );
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        for (n, (at, expected)) in ArrowBone::KNOWN.checks.iter().enumerate() {
            for k in 0..h(expected).len() {
                let mut game = game(IMAGE);
                game.memory[*at as usize + k] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    ArrowBone::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn another_exe_no_memory_and_failed_writes_are_reported_and_the_site_keeps_its_bytes() {
        let mut other = FakeGame::new(IMAGE, vec![0; 5_100_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            ArrowBone::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        let at = IMAGE + ArrowBone::KNOWN.site;
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_call = game(IMAGE);
        no_call.writes_allowed = 1;
        for (game, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut no_call, "the call to the routine could not be written"),
        ] {
            let site = game.at(at, 5);
            assert_eq!(Err(why.to_string()), ArrowBone::KNOWN.apply(game));
            assert_eq!(site, game.at(at, 5));
        }
    }
}
