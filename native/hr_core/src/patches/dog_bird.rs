use crate::game::{Game, Outcome, check_all, d, h, rel};

/// A seated player is offered a dead bird only when the bird is marked as lying in a blind; the mark was written only in the game of the dog's owner, so no other player in the blind could harvest a bird a dog had brought there.
/// The one instruction that clears the dog's "bird to fetch" when the dog lays the bird down is replaced by a call to a routine, which does that and then, when the bird is marked for the blind the dog has its place in, sends the mark to all players in the game's own message for "this animal is in this blind" (an unpatched game stores it too).
/// The routine keeps `ebx`, `esi`, `edi`, `ebp` and the stack; the game loads `eax`, `ecx`, `edx` and the flags again before it reads them.
/// Every place is checked before anything is written; on any other value nothing is written.
/// The game does not compare a player's blind with the bird's: a seated player within 3 m of a marked bird is offered it.
/// The mark is sent once, so a player who joins later must step out to harvest, as must a seated player for a bird outside a blind, which is never marked.
#[derive(Debug, Clone, Copy)]
pub struct DogBird {
    /// Offset from the image base of the replaced instruction, [`Self::LEN`] bytes.
    pub site: u32,
    /// Offset of the game's function that sends a 28-byte message to all players (`edi` the network manager, `esi` the message); without a connection it sends nothing.
    pub broadcast: u32,
    /// Offset of the global that holds the network code's owner, whose field +32 is the manager.
    pub network: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex (`@N` = the 4 bytes of image base + N).
    pub checks: &'static [(u32, &'static str)],
}

impl DogBird {
    pub const KNOWN: Self = Self {
        site: 3766798,
        broadcast: 580928,
        network: 16310268,
        checks: &[
            // the drop: the dog from the character, the dog data getter, the replaced clearing of the bird, and the next load
            (
                3766787,
                "8B 8B 74 04 00 00 E8 52 5B EC FF C7 80 A0 00 00 00 00 00 00 00 8B 93 B4 00 00 00",
            ),
            // the sending function: its cookie, then priority and reliability written into the message in esi
            (
                580928,
                "83 EC 34 A1 @12825424 33 C4 89 44 24 2C 66 C7 46 01 01 03",
            ),
            // the dog owner's write of the bird's mark
            (3766506, "8B 54 24 24 89 8F A4 14 00 00 89 87 A8 14 00 00"),
            // the receiver of the message writes the same two fields
            (
                1344082,
                "8B 4D 18 8B 55 14 89 90 A4 14 00 00 89 88 A8 14 00 00",
            ),
        ],
    };

    /// The replaced instruction's length.
    pub const LEN: usize = 10;

    /// The routine's size.
    pub const SIZE: usize = 94;

    /// The routine, for this image base and at this page address.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // push esi, edi; esi = the bird; the replaced clearing of the dog's bird; ecx = the dog
        c.extend(h("5657 8BB0A0000000 C780A0000000 00000000 8B8B74040000"));
        // edx = the blind the dog has its place in; none, or not the one the bird is marked for: done
        c.extend(h("8B91A4140000 83FAFF 7438 3B96A4140000 7530"));
        // the message, last field first: blind owner, blind item, population id, animal id, target 0 (all), sender, id 245; esi = the message
        // sending to all cannot pay a bird twice: the host gives it to the first player who claims it
        c.extend(h(
            "FFB6A8140000 52 8B861C120000 FF30 FFB6D4130000 6A00 6A00 68F5000000 89E6",
        ));
        // eax = the network code's owner, edi = the manager, call the sending function, drop the message
        c.push(161);
        c.extend(d(image.wrapping_add(self.network)));
        c.extend(h("8B7820 E8"));
        c.extend(rel(
            page.wrapping_add(c.len() as u32 - 1),
            5,
            image.wrapping_add(self.broadcast),
        ));
        c.extend(h("83C41C 5F5E C3"));
        c
    }

    /// Checks every place, then writes the routine and then the call to it in one write; nothing is written unless every check passed.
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
        // call the routine, then a 5-byte nop over the rest of the replaced instruction
        let site = image.wrapping_add(self.site);
        let mut jump = [0; Self::LEN];
        jump[0] = 232;
        jump[1..5].copy_from_slice(&rel(site, 5, page));
        jump[5..].copy_from_slice(&[15, 31, 68, 0, 0]);
        if game.write(site, &jump) {
            Ok(())
        } else {
            Err("the drop instruction could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use crate::patches::dog_answer::DogAnswer;
    use crate::patches::empty_fetch::EmptyFetch;
    use iced_x86::{Decoder, DecoderOptions, Mnemonic, Register};

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 3_800_000];
        for (at, expected) in DogBird::KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    /// The routine with the two fields that move: the network global's address and the call's distance.
    fn routine(network: &str, call: &str) -> String {
        format!(
            "56578BB0A0000000C780A0000000000000008B8B740400008B91A414000083FAFF74383B96A41400007530\
             FFB6A8140000528B861C120000FF30FFB6D41300006A006A0068F500000089E6\
             A1{network}8B7820E8{call}83C41C5F5EC3"
        )
    }

    #[test]
    fn the_routine_is_the_expected_bytes_with_the_page_above_and_below_the_image() {
        // image + 16310268 = the global; image + 580928 - (page + 88) = the call's distance
        for (image, page, network, call) in [
            (4194304, 67108864, "FCDF3801", "E8DC48FC"),
            (134217728, 67108864, "FCDFF808", "E8DC0804"),
        ] {
            let code = DogBird::KNOWN.code(image, page);
            assert_eq!(routine(network, call), hex(&code));
            assert_eq!(DogBird::SIZE, code.len());
            assert_eq!(94, code.len());
        }
    }

    #[test]
    fn the_routine_decodes_whole_and_both_refusals_jump_to_the_exit() {
        let code = DogBird::KNOWN.code(IMAGE, PAGE);
        let mut dec = Decoder::with_ip(32, &code, PAGE as u64, DecoderOptions::NONE);
        let (mut jumps, mut calls, mut depth, mut bytes) = (Vec::new(), Vec::new(), 0, 0);
        while dec.can_decode() {
            let i = dec.decode();
            assert!(!i.is_invalid());
            bytes += i.len();
            match i.mnemonic() {
                Mnemonic::Push => depth += 4,
                Mnemonic::Pop => depth -= 4,
                Mnemonic::Add if i.op0_register() == Register::ESP => {
                    depth -= i.immediate32() as i32
                }
                Mnemonic::Je | Mnemonic::Jne => jumps.push((i.near_branch32(), depth)),
                Mnemonic::Call => calls.push((i.near_branch32(), depth)),
                _ => {}
            }
        }
        assert_eq!(code.len(), bytes);
        assert_eq!(0, depth);
        // both refusals leave with only the two saved registers on the stack, to `pop edi`
        assert_eq!(vec![(PAGE + 91, 8), (PAGE + 91, 8)], jumps);
        assert_eq!(95, code[91]);
        // the two saved registers and the 28-byte message
        assert_eq!(vec![(IMAGE + 580928, 36)], calls);
    }

    #[test]
    fn the_real_site_is_the_clearing_instruction_inside_the_first_check() {
        let k = DogBird::KNOWN;
        let (at, expected) = k.checks[0];
        let e = expect(expected, IMAGE);
        assert_eq!(k.site, at + 11);
        assert_eq!("C780A000000000000000", hex(&e[11..11 + DogBird::LEN]));
        assert_eq!(k.broadcast, k.checks[1].0);
        assert_eq!(4, k.checks.len());
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_ten_site_bytes_in_one_write()
    {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            let before = g.memory.clone();
            assert_eq!(Ok(()), DogBird::KNOWN.apply(&mut g));
            let site = image + 3766798;
            assert_eq!(
                vec![PAGE, site],
                g.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(DogBird::KNOWN.code(image, PAGE), g.writes[0].1);
            assert_eq!(DogBird::SIZE, g.allocated);
            assert!(!g.last_writable);
            let call = &g.writes[1].1;
            assert_eq!(10, call.len());
            assert_eq!(232, call[0]);
            assert_eq!(
                PAGE,
                (site + 5).wrapping_add(u32::from_le_bytes(call[1..5].try_into().unwrap()))
            );
            assert_eq!("0F1F440000", hex(&call[5..]));
            for i in 0..before.len() {
                if !(3766798..3766808).contains(&i) {
                    assert_eq!(before[i], g.memory[i]);
                }
            }
        }
    }

    #[test]
    fn it_applies_with_or_without_the_other_fixes_of_the_same_function_in_either_order() {
        type Apply = fn(&mut FakeGame) -> Outcome;
        let neighbours: [(&[(u32, &str)], Apply); 3] = [
            (DogBird::KNOWN.checks, |g| DogBird::KNOWN.apply(g)),
            (DogAnswer::KNOWN.checks, |g| DogAnswer::KNOWN.apply(g)),
            (EmptyFetch::KNOWN.checks, |g| EmptyFetch::KNOWN.apply(g)),
        ];
        for order in [
            [0, 1, 2],
            [1, 2, 0],
            [2, 0, 1],
            [0, 2, 1],
            [2, 1, 0],
            [1, 0, 2],
        ] {
            let mut memory = vec![0; 3_800_000];
            for (at, expected) in neighbours.iter().flat_map(|n| n.0) {
                let e = expect(expected, IMAGE);
                memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
            }
            let mut g = FakeGame::new(IMAGE, memory);
            for n in order {
                assert_eq!(Ok(()), (neighbours[n].1)(&mut g), "{order:?}");
            }
        }
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        for (n, (at, expected)) in DogBird::KNOWN.checks.iter().enumerate() {
            for i in 0..expect(expected, IMAGE).len() {
                let mut g = game(IMAGE);
                g.memory[*at as usize + i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    DogBird::KNOWN.apply(&mut g)
                );
                assert!(g.writes.is_empty());
                assert_eq!(0, g.allocated);
            }
        }
    }

    #[test]
    fn an_unknown_image_a_second_start_and_failures_leave_the_site_as_it_was() {
        let mut unknown = FakeGame::new(0, vec![0; 16]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            DogBird::KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());

        let mut applied = game(IMAGE);
        assert_eq!(Ok(()), DogBird::KNOWN.apply(&mut applied));
        assert_eq!(
            Err("check 1 holds other values".into()),
            DogBird::KNOWN.apply(&mut applied)
        );
        assert_eq!(2, applied.writes.len());

        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_call = game(IMAGE);
        no_call.writes_allowed = 1;
        for (g, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut no_call, "the drop instruction could not be written"),
        ] {
            let site = g.at(IMAGE + 3766798, DogBird::LEN);
            assert_eq!(Err(why.to_string()), DogBird::KNOWN.apply(g));
            assert_eq!(site, g.at(IMAGE + 3766798, DogBird::LEN));
        }
    }
}
