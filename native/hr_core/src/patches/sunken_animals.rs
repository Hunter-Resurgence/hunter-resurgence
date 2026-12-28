use crate::game::{Game, Outcome, check_all, h, rel};

/// In a shared hunt a dead animal can sink into the ground as it dies, often with only its head and neck left above it (#1734).
///
/// The parts of a dead animal's physics body are loose (they fall) or held (they stay where the game puts them), and a held part passes through the ground. The game notes when it changes parts between the two,
/// and before the next physics step sets for each part what it collides with. An animal that dies while it lies down has its trunk and legs held. The games of the other players hold every dead animal as well,
/// and let it go when it is removed or they take it over, but do not note that change: the parts are loose and still pass through the ground. The bodies are used again and again, so the next dead animal of
/// that kind and size sinks in that player's game, also his own, and so can later ones that get the same body.
///
/// The last step of letting a body go is pointed at a routine that looks at what each part collides with. When one still passes through the ground it notes the change as the game does elsewhere, and what the
/// parts collide with is set before the next physics step, also when the body is used by another animal by then. Then it does the replaced step. It notes nothing else, as the player's own game lets a dead
/// animal go and holds it again on every tick, and each note costs a new setting of every part.
#[derive(Debug, Clone, Copy)]
pub struct SunkenAnimals {
    /// Offset from the image base of the last step of letting a body go: its 7 bytes (one instruction) are replaced by a jump to the routine and two filler bytes.
    pub site: u32,
    /// Offset of the instruction after it, where the routine jumps back.
    pub back: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex.
    pub checks: &'static [(u32, &'static str)],
}

impl SunkenAnimals {
    pub const KNOWN: Self = Self {
        site: 2259218,
        back: 2259225,
        checks: &[
            // letting a body go: only a held one (the animal's byte at +1148) or when told to, and only with a body (+192); its data at +72
            (
                2258827,
                "80 7D 08 00 75 0D 80 BE 7C 04 00 00 00 0F 84 7B 01 00 00 83 BE C0 00 00 00 00 0F 84 6E 01 00 00 8B 86 C0 00 00 00 8B 40 48 8B 48 18 8B 51 2C 8B 42 10",
            ),
            // the end of the loop before the site (its other way in lands on the site), the site and the function's end, which uses no register the routine changes
            (
                2259214,
                "3B F9 72 BE C6 86 7C 04 00 00 00 8B 4C 24 28 64 89 0D 00 00 00 00 59 5F 5B 8B E5 5D C2 04 00",
            ),
            // before a physics step: the note (the data's byte at +168) is read, then taken back
            (5083783, "80 BE A8 00 00 00 00"),
            (5083875, "74 69 C6 86 A8 00 00 00 00 8B 4B 2C 8B 59 10"),
            // and each part set: loose 10, held (its kind of motion 6) 11
            (
                5083926,
                "8B 46 18 8B 48 08 8B 04 B9 8B 48 2C 81 E1 00 00 FF FF 80 B8 D8 00 00 00 06 74 05 83 C9 0A EB 03 83 C9 0B 6A 01 6A 00 89 48 2C 8B 4A 6C 50 E8 E7 B9 24 00",
            ),
            // where the game itself notes a change: for a part to be loose only when it was held, for a part to be held every time; so a body whose parts are loose already is not set again
            (
                5083446,
                "80 BE D8 00 00 00 06 75 1C 6A 00 6A 01 6A 01 EB 06 6A 00 6A 01 6A 06 8B CE E8 CC 0A 25 00 C6 83 A8 00 00 00 01",
            ),
            // the list of parts (the data's +24) and their number (its +12)
            (5083749, "8B 5E 18 8B 7B 0C 3B F8"),
        ],
    };

    /// The whole of the routine.
    pub const SIZE: usize = 54;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        // mov eax, [esi+192] (the animal's body, checked by the function); mov eax, [eax+72] (its data); mov ecx, [eax+24]; mov edx, [ecx+12] (the number of parts); mov ecx, [ecx+8]
        let mut c = h("8B86C0000000 8B4048 8B4818 8B510C 8B4908");
        // next: dec edx; js done; mov edi, [ecx+edx*4]; mov edi, [edi+44]; and edi, 31; cmp edi, 11; jne next
        c.extend(h("4A 7815 8B3C91 8B7F2C 83E71F 83FF0B 75EF"));
        // mov byte [eax+168], 1 (the note); done: mov byte [esi+1148], 0 (the replaced instruction)
        c.extend(h("C680A800000001 C6867C04000000"));
        // jmp back after the site
        c.extend(h("E9"));
        c.extend(rel(page + 49, 5, image.wrapping_add(self.back)));
        c
    }

    /// Checks every place, then writes the routine and points the site at it; nothing is written unless every check passed.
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
        // the site in one write, after the routine: until it lands no code points at the routine
        let site = image.wrapping_add(self.site);
        let mut jump = h("E9");
        jump.extend(rel(site, 5, page));
        jump.extend(h("90 90"));
        if game.write(site, &jump) {
            Ok(())
        } else {
            Err("the jump to the routine could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use iced_x86::{Decoder, DecoderOptions};

    const K: SunkenAnimals = SunkenAnimals::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 5_100_000];
        for (at, expected) in K.checks {
            let e = h(expected);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn letting_a_body_go_notes_a_part_that_passes_through_the_ground_then_does_the_replaced_step() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            assert_eq!(Ok(()), K.apply(&mut g));
            let site = g.at(image + K.site, 7);
            let jump =
                Decoder::with_ip(32, &site, (image + K.site) as u64, DecoderOptions::NONE).decode();
            assert_eq!(PAGE, jump.near_branch32());
            let code: Vec<_> =
                Decoder::with_ip(32, &g.writes[0].1, PAGE as u64, DecoderOptions::NONE)
                    .into_iter()
                    .collect();
            let next = code[5].ip32();
            let done = code[13].ip32();
            assert_eq!(
                vec![
                    "mov eax,[esi+0C0h]".to_string(),
                    "mov eax,[eax+48h]".into(),
                    "mov ecx,[eax+18h]".into(),
                    "mov edx,[ecx+0Ch]".into(),
                    "mov ecx,[ecx+8]".into(),
                    "dec edx".into(),
                    format!("js short {done:08X}h"),
                    "mov edi,[ecx+edx*4]".into(),
                    "mov edi,[edi+2Ch]".into(),
                    "and edi,1Fh".into(),
                    "cmp edi,0Bh".into(),
                    format!("jne short {next:08X}h"),
                    "mov byte ptr [eax+0A8h],1".into(),
                    "mov byte ptr [esi+47Ch],0".into(),
                ],
                code[..14].iter().map(|i| i.to_string()).collect::<Vec<_>>()
            );
            assert_eq!(15, code.len());
            assert_eq!(image + K.back, code[14].near_branch32());
        }
    }

    #[test]
    fn the_routine_does_the_very_step_it_replaces_and_reads_the_places_the_game_reads() {
        let code = K.code(0, 0);
        let (at, end) = K.checks[1];
        let end = h(end);
        let (site, back) = ((K.site - at) as usize, (K.back - at) as usize);
        assert_eq!(end[site..back], code[42..49]);
        // the function's own way from the animal to the body's data
        let (_, start) = K.checks[0];
        assert_eq!(h(start)[32..41], code[..9]);
        // the note's place, as the game writes and reads it
        let (_, notes) = K.checks[5];
        assert_eq!(h(notes)[32..], code[37..42]);
        let (_, reads) = K.checks[2];
        assert_eq!(h(reads)[2..6], code[37..41]);
        // the list of parts, their number, and in a part what it collides with, of which a held part gets 11
        let (_, parts) = K.checks[6];
        assert_eq!([h(parts)[2], h(parts)[5]], [code[11], code[14]]);
        let (_, sets) = K.checks[4];
        assert_eq!(
            [h(sets)[2], h(sets)[5], h(sets)[11], h(sets)[34]],
            [code[11], code[17], code[26], code[32]]
        );
    }

    #[test]
    fn only_the_seven_site_bytes_change_and_after_the_routine() {
        let mut g = game(IMAGE);
        let mut expected = g.memory.clone();
        assert_eq!(Ok(()), K.apply(&mut g));
        assert_eq!(2, g.writes.len());
        assert_eq!((PAGE, K.code(IMAGE, PAGE)), g.writes[0]);
        assert_eq!(SunkenAnimals::SIZE, g.writes[0].1.len());
        assert_eq!(SunkenAnimals::SIZE, g.allocated);
        assert_eq!((IMAGE + K.site, 7), (g.writes[1].0, g.writes[1].1.len()));
        expected[K.site as usize..K.back as usize].copy_from_slice(&g.writes[1].1);
        assert!(expected == g.memory);
        // a second application finds the jump and changes nothing
        assert_eq!(Err("check 2 holds other values".into()), K.apply(&mut g));
        assert_eq!(2, g.writes.len());
    }

    #[test]
    fn any_other_value_in_a_checked_place_writes_nothing() {
        for (n, (at, e)) in K.checks.iter().enumerate() {
            for i in [0, h(e).len() - 1] {
                let mut g = game(IMAGE);
                g.memory[*at as usize + i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    K.apply(&mut g)
                );
                assert!(g.writes.is_empty());
                assert_eq!(0, g.allocated);
            }
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1;
        for (mut g, why) in [
            (no_page, "no memory could be allocated in the game"),
            (no_routine, "the routine could not be written"),
            (no_jump, "the jump to the routine could not be written"),
        ] {
            let site = g.at(IMAGE + K.site, 7);
            assert_eq!(Err(why.to_string()), K.apply(&mut g));
            assert_eq!(site, g.at(IMAGE + K.site, 7));
        }
    }
}
