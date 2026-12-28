use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The lodge inventory stays locked after a fast travel from one tent to another, or to the same tent (#2685).
///
/// A tent has an area of 5 m around it. Walking into it reports "entered" and opens the lodge inventory, walking out reports "left" and closes it. A fast travel closes it too. When it starts at a tent, the area of the
/// tent left behind reports "left" only after the arrival, which closes what the new tent has just opened. A travel to the same tent reports nothing, as the hunter never left its area.
///
/// Every tent has a step of its own in each frame. For a tent that stands already, that step now goes through a routine: the tent's area holds the hunter, he is within 6 m of it, but no tent has opened the lodge
/// inventory for him: the area's own "entered" is reported again. The game's answer opens it at once, so this happens once per arrival.
///
/// It cannot stay open away from a tent: only an area that holds the hunter reports, and such an area always reports "left" later, also when the tent is taken down. The distance is for the frame of the travel, in
/// which the area of the tent left behind still holds him.
#[derive(Debug, Clone, Copy)]
pub struct TentLodgeAccess {
    /// Offset from the image base of the jump a standing tent takes in its step of the frame: its 4-byte distance (from the third byte on) is pointed at the routine.
    pub site: u32,
    /// Offset of the end of that step, where the jump went.
    pub end: u32,
    /// Offset of the pointer to the game's list of characters, whose first player (+88) is the one of this PC.
    pub characters: u32,
    /// Offset of the function that reports an event.
    pub send: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes (`@N`: the address of offset N).
    pub checks: &'static [(u32, &'static str)],
}

impl TentLodgeAccess {
    pub const KNOWN: Self = Self {
        site: 970387,
        end: 970649,
        characters: 16311816,
        send: 6947616,
        checks: &[
            // the tent's step: a standing tent (its state, +420, is 0; 1 is a tent to be put up when the hunter is near, 2 one that was taken up) jumps to the end (the site)
            (970378, "8B F1 83 BE A4 01 00 00 01 0F 85 00 01 00 00"),
            // the rest of the step: the player of this PC, his character (+5620), where he (+272, +280) and the tent (+112, +120) are
            (
                970393,
                "A1 @16311816 8B 40 58 8B 00 8B 80 F4 15 00 00 F3 0F 10 80 18 01 00 00 F3 0F 10 88 10 01 00 00 F3 0F 5C 4E 70 F3 0F 5C 46 78",
            ),
            // the tent is put up: state 0, and its object in the world (+328)
            (
                970477,
                "F3 0F 10 86 50 01 00 00 C7 86 A4 01 00 00 00 00 00 00 8B 8E 48 01 00 00",
            ),
            // the end of the step takes esi back from the stack and needs no other register
            (970649, "8B 4C 24 18 64 89 0D 00 00 00 00 59 5E 8B E5 5D C3"),
            // the tent's object holds its area (+344); taking the tent down switches the area off
            (
                976762,
                "8B 8E 58 01 00 00 8B 51 18 8B 82 80 00 00 00 83 C1 18 6A 00 FF D0",
            ),
            // switching an area off: bit 1 of its word at +104 is cleared, and "left" is reported for all it holds (its list at +64)
            (307296, "B9 FE FF 00 00 66 21 4B 50"),
            (307325, "8D 7B 28 52 57"),
            // the number of those it holds is at +16 of the list
            (6363082, "8B 74 24 10 8B 46 10"),
            // an area reports "entered": only when it is on, its event (+208) with the character
            (308685, "0F B7 46 68 A8 01"),
            (308816, "57 81 C6 D0 00 00 00 56 E8 C3 4C 65 00"),
            // reporting an event takes the two values from the stack
            (6947616, "55 8B EC 83 E4 F8 6A FF"),
            (6947834, "8B E5 5D C2 08 00"),
            // the hunter's answers: 32 of his places (+4824) is set for "entered a tent's area" and taken for "left"
            (1856297, "6A 01 B9 20 00 00 00 8B C3 E8 49 3B 00 00"),
            (1856360, "6A 00 B9 20 00 00 00 8B C3 E8 0A 3B 00 00"),
            (1871500, "09 88 D8 12 00 00 EB 08 F7 D1 21 88 D8 12 00 00"),
        ],
    };

    /// The whole of the routine.
    pub const SIZE: usize = 137;

    /// The routine for an image loaded at `image`, written at `page`; esi is the tent, and the flags are those of the comparison of its state with 1.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // the short jumps to the end, by their place in the code
        let mut ends = Vec::new();
        let mut end_if = |c: &mut Vec<u8>, jump: &str| {
            c.extend(h(jump));
            c.push(0);
            ends.push(c.len());
        };
        // jae: the tent does not stand (2)
        end_if(&mut c, "73");
        // mov eax, [esi+328]; test eax, eax; je: no object in the world
        c.extend(h("8B8648010000 85C0"));
        end_if(&mut c, "74");
        // mov edx, [eax+344]; test edx, edx; je: no area
        c.extend(h("8B9058010000 85D2"));
        end_if(&mut c, "74");
        // test byte [edx+104], 1; je: the area is off
        c.extend(h("F6426801"));
        end_if(&mut c, "74");
        // cmp dword [edx+80], 0; je: nobody in it (it only ever holds the living hunter of this PC)
        c.extend(h("837A5000"));
        end_if(&mut c, "74");
        // the player: mov eax, [characters]; mov eax, [eax+88]; mov eax, [eax]
        c.extend(h("A1"));
        c.extend(d(image.wrapping_add(self.characters)));
        c.extend(h("8B4058 8B00"));
        // test byte [eax+4824], 32; jne: a tent has opened the lodge inventory already
        c.extend(h("F680D812000020"));
        end_if(&mut c, "75");
        // mov ecx, [eax+5620]: his character
        c.extend(h("8B88F4150000"));
        // the square of the distance on the ground, as in the tent's own step: xmm0 = ([ecx+272] - [esi+112])² + ([ecx+280] - [esi+120])²
        c.extend(h(
            "F30F108110010000 F30F5C4670 F30F59C0 F30F108918010000 F30F5C4E78 F30F59C9 F30F58C1",
        ));
        // mov eax, 36.0; movd xmm1, eax; comiss xmm1, xmm0; jb: more than 6 m
        c.extend(h("B8"));
        c.extend(36f32.to_le_bytes());
        c.extend(h("660F6EC8 0F2FC8"));
        end_if(&mut c, "72");
        // push ecx; add edx, 208; push edx; call: "entered" with his character
        c.extend(h("51 81C2D0000000 52 E8"));
        c.extend(rel(
            page + c.len() as u32 - 1,
            5,
            image.wrapping_add(self.send),
        ));
        for from in ends {
            c[from - 1] = (c.len() - from) as u8;
        }
        c.extend(h("E9"));
        c.extend(rel(
            page + c.len() as u32 - 1,
            5,
            image.wrapping_add(self.end),
        ));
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
        if game.write(site + 2, &rel(site, 6, page)) {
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
    use crate::game::expect;
    use iced_x86::{Decoder, DecoderOptions, Instruction, Mnemonic};

    const K: TentLodgeAccess = TentLodgeAccess::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 7_000_000];
        for (at, expected) in K.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn decode(code: &[u8], at: u32) -> Vec<Instruction> {
        Decoder::with_ip(32, code, at as u64, DecoderOptions::NONE)
            .into_iter()
            .collect()
    }

    #[test]
    fn a_standing_tents_jump_goes_through_the_routine_and_every_way_ends_where_it_ended() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            let site = decode(&g.at(image + K.site, 6), image + K.site);
            assert_eq!(image + K.end, site[0].near_branch32());
            assert_eq!(Ok(()), K.apply(&mut g));
            let site = decode(&g.at(image + K.site, 6), image + K.site);
            assert_eq!(Mnemonic::Jne, site[0].mnemonic());
            assert_eq!(PAGE, site[0].near_branch32());

            let code = decode(&g.writes[0].1, PAGE);
            let last = code.last().unwrap();
            assert_eq!(Mnemonic::Jmp, last.mnemonic());
            assert_eq!(image + K.end, last.near_branch32());
            let jumps: Vec<u32> = code
                .iter()
                .filter(|i| {
                    use Mnemonic::*;
                    matches!(i.mnemonic(), Jae | Jb | Je | Jne)
                })
                .map(|i| i.near_branch32())
                .collect();
            assert_eq!(vec![last.ip32(); 7], jumps);
            let calls: Vec<u32> = code
                .iter()
                .filter(|i| i.mnemonic() == Mnemonic::Call)
                .map(|i| i.near_branch32())
                .collect();
            assert_eq!(vec![image + K.send], calls);
            // the player's list at its place in the loaded image
            assert!(
                code.iter()
                    .any(|i| i.memory_displacement32() == image + K.characters)
            );
        }
    }

    #[test]
    fn only_the_jumps_distance_changes_and_after_the_routine() {
        let mut g = game(IMAGE);
        let mut expected = g.memory.clone();
        assert_eq!(Ok(()), K.apply(&mut g));
        assert_eq!(2, g.writes.len());
        assert_eq!((PAGE, K.code(IMAGE, PAGE)), g.writes[0]);
        assert_eq!(TentLodgeAccess::SIZE, g.writes[0].1.len());
        assert_eq!(TentLodgeAccess::SIZE, g.allocated);
        assert_eq!(
            (IMAGE + K.site + 2, 4),
            (g.writes[1].0, g.writes[1].1.len())
        );
        expected[K.site as usize + 2..K.site as usize + 6].copy_from_slice(&g.writes[1].1);
        assert!(expected == g.memory);
        // a second application finds the routine's jump and changes nothing
        assert_eq!(Err("check 1 holds other values".into()), K.apply(&mut g));
        assert_eq!(2, g.writes.len());
    }

    #[test]
    fn any_other_value_in_a_checked_place_writes_nothing() {
        for (n, (at, e)) in K.checks.iter().enumerate() {
            for i in 0..expect(e, IMAGE).len() {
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
            let site = g.at(IMAGE + K.site, 6);
            assert_eq!(Err(why.to_string()), K.apply(&mut g));
            assert_eq!(site, g.at(IMAGE + K.site, 6));
        }
    }

    /// The patched step run as code: which tents report "entered".
    #[cfg(all(windows, target_arch = "x86"))]
    #[test]
    fn entered_is_reported_only_for_a_standing_tent_that_holds_a_hunter_without_lodge_access() {
        use windows_sys::Win32::System::Memory::{
            MEM_COMMIT, MEM_RELEASE, MEM_RESERVE, PAGE_EXECUTE_READWRITE, VirtualAlloc, VirtualFree,
        };

        /// The page and the test's objects lie behind the image's globals.
        const DATA: u32 = 16_400_000;
        const SPAN: usize = 16_500_000;
        // SAFETY: a fresh range, read and written only inside its span, freed at the end of the test.
        let base = unsafe {
            VirtualAlloc(
                std::ptr::null(),
                SPAN,
                MEM_COMMIT | MEM_RESERVE,
                PAGE_EXECUTE_READWRITE,
            )
        }
        .cast::<u8>();
        assert!(!base.is_null());
        let put = |at: u32, bytes: &[u8]| {
            assert!(at as usize + bytes.len() <= SPAN);
            unsafe { base.add(at as usize).copy_from(bytes.as_ptr(), bytes.len()) };
        };
        let image = base as u32;
        let set = |at: u32, v: u32| put(at, &v.to_le_bytes());
        let get = |at: u32| unsafe { base.add(at as usize).cast::<u32>().read_unaligned() };

        let page = DATA;
        let [
            entry,
            list,
            first,
            player,
            character,
            tent,
            object,
            area,
            seen,
        ] = [1, 2, 3, 4, 12, 16, 17, 18, 19].map(|n| DATA + n * 1024);
        let mut fake = game(image);
        fake.page_at = image + page;
        assert_eq!(Ok(()), K.apply(&mut fake));
        put(K.site - 9, &fake.at(image + K.site - 9, 15));
        put(page, &fake.writes[0].1);
        // the test's way in: push esi; mov ecx, [esp+8]; jmp the step at "mov esi, ecx"
        put(
            entry,
            &[
                h("56 8B4C2408 E9").as_slice(),
                &rel(entry + 5, 5, K.site - 9),
            ]
            .concat(),
        );
        // the step's end: pop esi; ret
        put(K.end, &h("5E C3"));
        // reporting: count it and keep the two values; ret 8
        put(
            K.send,
            &expect(
                &format!(
                    "FF05 @{} 8B442404 A3 @{} 8B442408 A3 @{} C20800",
                    seen,
                    seen + 4,
                    seen + 8
                ),
                image,
            ),
        );
        set(K.characters, image + list);
        set(list + 88, image + first);
        set(first, image + player);
        set(player + 5620, image + character);
        // SAFETY: the routine takes the tent and keeps the registers a C function keeps.
        let run: extern "C" fn(u32) = unsafe { std::mem::transmute(base.add(entry as usize)) };

        struct Case {
            state: u32,
            object: bool,
            area: bool,
            word: u32,
            held: u32,
            places: u32,
            away: (f32, f32),
        }
        let at_tent = || Case {
            state: 0,
            object: true,
            area: true,
            word: 11,
            held: 1,
            places: 0,
            away: (3.0, -4.0),
        };
        let cases = [
            ("at the tent, locked", at_tent(), 1),
            (
                "other places are set",
                Case {
                    places: 0xFFFF_FFDF,
                    ..at_tent()
                },
                1,
            ),
            (
                "just under 6 m",
                Case {
                    away: (0.0, 5.99),
                    ..at_tent()
                },
                1,
            ),
            (
                "open already",
                Case {
                    places: 32,
                    ..at_tent()
                },
                0,
            ),
            (
                "taken up",
                Case {
                    state: 2,
                    ..at_tent()
                },
                0,
            ),
            (
                "no object",
                Case {
                    object: false,
                    ..at_tent()
                },
                0,
            ),
            (
                "no area",
                Case {
                    area: false,
                    ..at_tent()
                },
                0,
            ),
            (
                "area off",
                Case {
                    word: 10,
                    ..at_tent()
                },
                0,
            ),
            (
                "nobody in the area",
                Case {
                    held: 0,
                    ..at_tent()
                },
                0,
            ),
            (
                "the tent left behind",
                Case {
                    away: (4.3, 4.3),
                    ..at_tent()
                },
                0,
            ),
            (
                "far away",
                Case {
                    away: (-900.0, 0.0),
                    ..at_tent()
                },
                0,
            ),
            (
                "no place yet",
                Case {
                    away: (f32::NAN, 0.0),
                    ..at_tent()
                },
                0,
            ),
        ];
        for (name, c, expected) in cases {
            set(tent + 420, c.state);
            set(tent + 328, if c.object { image + object } else { 0 });
            set(object + 344, if c.area { image + area } else { 0 });
            set(area + 104, c.word);
            set(area + 80, c.held);
            set(player + 4824, c.places);
            set(tent + 112, 100.0f32.to_bits());
            set(tent + 120, (-200.0f32).to_bits());
            set(character + 272, (100.0 + c.away.0).to_bits());
            set(character + 280, (-200.0 + c.away.1).to_bits());
            put(seen, &[0; 12]);
            run(image + tent);
            let one = [1, image + area + 208, image + character];
            assert_eq!(
                if expected == 1 { one } else { [0; 3] },
                [get(seen), get(seen + 4), get(seen + 8)],
                "{name}"
            );
        }
        // SAFETY: the range of this test, which nothing uses any more.
        unsafe { VirtualFree(base.cast(), 0, MEM_RELEASE) };
    }
}
