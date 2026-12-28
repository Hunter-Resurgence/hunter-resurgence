use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The Cupid arrow has one model, made for the compound bows: on the two recurve bows that take it, its tip lies 17 cm further back than the normal recurve arrow's, so the aim looks different.
/// Points the call that gives the bow the ammunition's properties, and the call that makes the flying arrow's model, at two small functions in one page:
/// with a Cupid arrow on the Modern or Carbon recurve bow they hand the game the normal recurve arrow's model. Every other bow and arrow passes through, and only the drawn model changes.
/// Another player's flying arrow carries no bow, so it keeps the Cupid model. Nothing is written unless every check passed.
/// A Cupid arrow is lighter than a normal one, so on these bows the same aim need not give the same hit. Another player's is drawn as the normal arrow while on the bow.
pub struct CupidArrow {
    /// Offset from the image base of the call that reads the properties for the arrow on the bow.
    pub bow: u32,
    /// The call that makes the flying arrow's model.
    pub flight: u32,
    /// The game's function for the properties of the ammunition in a magazine.
    pub properties: u32,
    /// The game's function that makes a model instance from a name.
    pub instance: u32,
    /// The places checked before anything is written, in order: the offset and the expected bytes as hex.
    pub checks: &'static [(u32, &'static str)],
}

impl CupidArrow {
    pub const KNOWN: Self = Self {
        bow: 1096531,
        flight: 4196705,
        properties: 1107504,
        instance: 4799712,
        checks: &[
            // on the bow: the magazine to eax, its weapon kept, the call, the result kept
            (
                1096522,
                "8B 03 8B 70 54 89 74 24 1C E8 D8 2A 00 00 89 44 24 30 85 C0",
            ),
            // what it reads of the result: size and place of the first model name, size and place of the second
            (1096828, "39 7B 4C"),
            (1096857, "8D 43 3C"),
            (1097153, "83 7B 68 00"),
            (1097182, "83 C3 58"),
            // in flight: the properties from the arrow, the pushes with the name, the call, the model stored in the arrow
            (
                4196658,
                "8B 8D E8 00 00 00 F3 0F 10 05 @10751384 6A 01 6A 00 6A 01 53 83 C1 3C C7 45 10 09 00 00 00 F3 0F 11 85 C8 00 00 00 8B 15 @16311848 51 52 E8 7A 33 09 00 6A 68 89 85 34 01 00 00",
            ),
            // the properties function: the weapon of the magazine; its end: the row's place, 4 bytes past the item id, or nothing
            (1107504, "56 8B F0 8B 46 54 57 85 C0 74 5B"),
            (
                1107583,
                "3B F8 73 13 8B 8E F8 06 00 00 69 FF A4 00 00 00 8D 44 0F 04 5F 5E C3 5F 33 C0 5E C3",
            ),
            // the model function's start reads no register it was given
            (
                4799712,
                "55 8B EC 83 E4 F8 6A FF 68 @8961701 64 A1 00 00 00 00 50",
            ),
        ],
    };

    /// The page: the bow function at its start, the flight function, the stand-in for the properties and the model's name; `SIZE` is the whole.
    pub const FLIGHT_AT: u32 = 64;
    pub const PROPERTIES_AT: u32 = 128;
    pub const NAME_AT: u32 = 288;
    pub const SIZE: usize = 352;
    /// The normal recurve arrow's model, as that item names it.
    pub const NAME: &'static str = r"models\weapons\RecurveBow01\RecurveBow01_LOD1-Arrow.rbm";

    /// The page for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        // On the bow: eax = magazine in; the properties or nothing out, as the function it calls.
        let bow = [
            // push eax; call the properties function; pop ecx (the magazine); test eax; jz ret
            &h("50 E8")[..],
            &rel(page.wrapping_add(1), 5, image.wrapping_add(self.properties)),
            &h("59 85C0 7427"),
            // the row's item id: cmp dword [eax-4], 163 (the Cupid arrow); jne ret
            &h("8178FCA3000000 751E"),
            // the magazine's weapon, its item id: 138 or 386 (the two recurve bows), else ret
            &h("8B4954 8B8914010000 81F98A000000 7408 81F982010000 7505"),
            // mov eax, the stand-in; ret
            &h("B8"),
            &d(page.wrapping_add(Self::PROPERTIES_AT)),
            &h("C3"),
        ]
        .concat();
        // Flight: ebp = the arrow, [esp+8] = the address of the model's name.
        let mut flight = [
            // the arrow's ammunition item: not 163, jump on
            &h("81BDE0000000A3000000 7528")[..],
            // the arrow's bow (none for another player's arrow), its item id: 138 or 386, else jump on
            &h("8B8DF4000000 85C9 741E 8B8914010000 81F98A000000 7408 81F982010000 7508"),
            // mov dword [esp+8], the stand-in's first name
            &h("C7442408"),
            &d(page.wrapping_add(Self::PROPERTIES_AT + 0x3C)),
        ]
        .concat();
        // jmp to the model function, which returns to the game
        let jump = page.wrapping_add(Self::FLIGHT_AT + flight.len() as u32);
        flight.push(0xE9);
        flight.extend(rel(jump, 5, image.wrapping_add(self.instance)));
        // the name as the game keeps text: where the characters are, 12 unused bytes, the count, the capacity, 4 unused bytes
        let name = [
            &d(page.wrapping_add(Self::NAME_AT))[..],
            &[0; 12],
            &d(Self::NAME.len() as u32),
            &d(63),
            &d(0),
        ]
        .concat();
        let mut out = vec![0xCC; Self::PROPERTIES_AT as usize];
        out[..bow.len()].copy_from_slice(&bow);
        out[Self::FLIGHT_AT as usize..][..flight.len()].copy_from_slice(&flight);
        out.resize(Self::SIZE, 0);
        // the two names of the properties, the only fields the two places read
        let properties = Self::PROPERTIES_AT as usize;
        out[properties + 0x3C..][..name.len()].copy_from_slice(&name);
        out[properties + 0x58..][..name.len()].copy_from_slice(&name);
        out[Self::NAME_AT as usize..][..Self::NAME.len()].copy_from_slice(Self::NAME.as_bytes());
        out
    }

    fn call(image: u32, at: u32, target: u32) -> Vec<u8> {
        [&h("E8")[..], &rel(image.wrapping_add(at), 5, target)].concat()
    }

    /// Checks every place, then writes the page and points the two calls at it.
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
            return Err("the functions could not be written".into());
        }
        // each call works alone: a failure between them leaves one arrow drawn as before
        for (at, target) in [
            (self.flight, page.wrapping_add(Self::FLIGHT_AT)),
            (self.bow, page),
        ] {
            if !game.write(image.wrapping_add(at), &Self::call(image, at, target)) {
                return Err("the calls could not be written".into());
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use crate::patches::log_lock::tests::decodes;

    /// A synthetic exe holding only the checked places, at their real offsets.
    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; 4_800_000];
        for (at, expected) in CupidArrow::KNOWN.checks {
            let bytes = expect(expected, image);
            memory[*at as usize..][..bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    fn target(game: &mut FakeGame, at: u32) -> u32 {
        let image = game.image();
        let call = game.at(image + at, 5);
        assert_eq!(call[0], 0xE8);
        (image + at + 5).wrapping_add(u32::from_le_bytes(call[1..5].try_into().unwrap()))
    }

    #[test]
    fn the_checked_calls_are_the_games_own_calls_and_end_at_the_patched_places() {
        let known = CupidArrow::KNOWN;
        let mut game = game(IMAGE);
        assert_eq!(target(&mut game, known.bow), IMAGE + known.properties);
        assert_eq!(target(&mut game, known.flight), IMAGE + known.instance);
    }

    #[test]
    fn on_the_expected_bytes_the_two_calls_point_into_the_page() {
        let known = CupidArrow::KNOWN;
        // the page above the image, then below it
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            assert_eq!(known.apply(&mut game), Ok(()));
            assert_eq!(
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>(),
                [PAGE, image + known.flight, image + known.bow]
            );
            assert_eq!(game.writes[0].1, known.code(image, PAGE));
            assert_eq!(game.allocated, CupidArrow::SIZE);
            assert_eq!(target(&mut game, known.bow), PAGE);
            assert_eq!(target(&mut game, known.flight), PAGE + 64);
        }
        // the whole of each written call, for the image at 4194304: flight, bow
        let mut game = game(IMAGE);
        assert_eq!(known.apply(&mut game), Ok(()));
        let calls: Vec<_> = game.writes[1..].iter().map(|w| w.1.clone()).collect();
        assert_eq!(calls, [h("E8DAF67F03"), h("E8A844AF03")]);
    }

    #[test]
    fn any_other_value_at_either_end_of_any_checked_place_writes_nothing() {
        let known = CupidArrow::KNOWN;
        for (i, (at, expected)) in known.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let at = *at as usize
                    + if last {
                        expect(expected, IMAGE).len() - 1
                    } else {
                        0
                    };
                game.memory[at] = game.memory[at].wrapping_add(1);
                assert_eq!(
                    known.apply(&mut game),
                    Err(format!("check {} holds other values", i + 1))
                );
                assert!(game.writes.is_empty());
                assert_eq!(game.allocated, 0);
            }
        }
    }

    #[test]
    fn an_unreadable_game_or_no_memory_writes_nothing() {
        let known = CupidArrow::KNOWN;
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            known.apply(&mut unknown),
            Err("the game's memory could not be read".into())
        );
        assert!(unknown.writes.is_empty());
        let mut full = game(IMAGE);
        full.can_allocate = false;
        assert_eq!(
            known.apply(&mut full),
            Err("no memory could be allocated in the game".into())
        );
        assert!(full.writes.is_empty());
    }

    #[test]
    fn a_failed_write_is_reported_and_nothing_after_it_is_written() {
        let known = CupidArrow::KNOWN;
        for failed in 0..3 {
            let mut game = game(IMAGE);
            game.refused = Some(failed);
            let why = if failed == 0 {
                "the functions could not be written"
            } else {
                "the calls could not be written"
            };
            assert_eq!(known.apply(&mut game), Err(why.into()));
            // the failed write is the last one asked for
            assert_eq!(game.writes.len(), failed + 1);
            // the call on the bow is last, so it keeps the game's function
            assert_eq!(target(&mut game, known.bow), IMAGE + known.properties);
            // the flight call is written before it and stays
            let flight = if failed == 2 {
                PAGE + 64
            } else {
                IMAGE + known.instance
            };
            assert_eq!(target(&mut game, known.flight), flight);
        }
    }

    #[test]
    fn the_page_is_the_two_functions_the_properties_and_the_name() {
        // for an image at 4194304 and a page at 67108864, the fields worked out from those addresses
        let page = CupidArrow::KNOWN.code(4194304, 67108864);
        assert_eq!(page.len(), 352);
        // the call to the game's function, the Cupid arrow and the two bows, the stand-in's address
        assert_eq!(
            page[..51],
            h(
                "50 E8 2AE650FC 59 85C0 7427 8178FCA3000000 751E 8B4954 8B8914010000 81F98A000000 7408 81F982010000 7505 B8 80000004 C3"
            )
        );
        assert_eq!(page[51..64], [0xCC; 13]);
        // the arrow's item and bow, the new name's address, the jump to the game's function
        assert_eq!(
            page[64..121],
            h(
                "81BDE0000000A3000000 7528 8B8DF4000000 85C9 741E 8B8914010000 81F98A000000 7408 81F982010000 7508 C7442408 BC000004 E9 673C89FC"
            )
        );
        assert_eq!(page[121..128], [0xCC; 7]);
        // the properties: zero but for the two names
        let name = h("20010004 000000000000000000000000 37000000 3F000000 00000000");
        assert_eq!(page[128..188], [0; 60]);
        assert_eq!(page[188..216], name);
        assert_eq!(page[216..244], name);
        assert_eq!(page[244..288], [0; 44]);
        assert_eq!(
            &page[288..344],
            b"models\\weapons\\RecurveBow01\\RecurveBow01_LOD1-Arrow.rbm\0"
        );
        assert_eq!(page[344..], [0; 8]);

        // every field that holds an address or a distance, for a page at 94830592
        let other = CupidArrow::KNOWN.code(4194304, 94830592);
        assert_eq!(
            other[..51],
            h(
                "50 E8 2AE6A9FA 59 85C0 7427 8178FCA3000000 751E 8B4954 8B8914010000 81F98A000000 7408 81F982010000 7505 B8 8000A705 C3"
            )
        );
        assert_eq!(
            other[64..121],
            h(
                "81BDE0000000A3000000 7528 8B8DF4000000 85C9 741E 8B8914010000 81F98A000000 7408 81F982010000 7508 C7442408 BC00A705 E9 673CE2FA"
            )
        );
        let name = h("2001A705 000000000000000000000000 37000000 3F000000 00000000");
        assert_eq!(other[188..216], name);
        assert_eq!(other[216..244], name);
    }

    #[test]
    fn the_functions_decode_as_whole_instructions() {
        for (image, at) in [(4194304, 67108864), (134217728, 2097152)] {
            let page = CupidArrow::KNOWN.code(image, at);
            decodes(&page[..51], at);
            decodes(&page[64..121], at + 64);
        }
    }
}
