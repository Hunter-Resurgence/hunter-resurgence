use crate::game::{Game, Outcome, check_all, h, rel};

/// A weapon's loose parts are created visible, and which of them belong with or without an extra sight is only sorted out after a hide. A weapon that goes from the backpack straight
/// into the hands, with a sight fitted in the same inventory visit, is only ever told to show, so both sights stay.
/// Points the call that hands the player the weapon after an inventory move at a small function that hides a weapon first, then jumps to the game's own function, which shows it and
/// decides each part. An item that is no weapon, an empty hand and every other case go to the game's function unchanged. Nothing is written unless every check passed.
/// This also mounts what a swap without an extra sight left as an empty mount until the weapon was put away and taken out. Where the data allow a weapon's own sight beside an extra one, both stay.
/// On the ground the double sight shows only once the game has the sight loaded.
pub struct BuiltInSight {
    /// Offset from the image base of the call that wields after an inventory move, pointed at the function.
    pub site: u32,
    /// The game's function from the wield state to the equipment slot (changes only eax).
    pub slot: u32,
    /// The game's function that wields.
    pub wield: u32,
    /// The places checked before anything is written, in order: the offset and the expected bytes as hex.
    pub checks: &'static [(u32, &'static str)],
}

impl BuiltInSight {
    pub const KNOWN: Self = Self {
        site: 4174341,
        slot: 4174784,
        wield: 3088672,
        checks: &[
            // the whole function around the call, with the call itself
            (
                4174304,
                "51 8B 91 D0 01 00 00 8B C2 E8 D2 01 00 00 83 7C C1 40 00 8B 81 DC 01 00 00 75 09 6A 00 E8 1E 6F EF FF 59 C3 52 E8 16 6F EF FF 59 C3",
            ),
            // the slot function: its range test and its jump
            (4174784, "40 83 F8 11 77 6E FF 24 85"),
            // the wield function's start: it takes the character in eax
            (3088672, "51 0F 57 C0 55 8B 6C 24 0C 56 8B F0"),
            // the weapon's own visibility function skips a part whose mark already has the wanted value
            (
                1074849,
                "8A 48 20 8A 54 24 1C 80 E1 01 3A CA 0F 84 CB 00 00 00",
            ),
            // where the two virtual functions the routine calls are, as the game's own hide before a move calls them: is it a weapon, show or hide
            (4174186, "8B 06 8B 90 A8 00 00 00 8B CE FF D2 84 C0"),
            (4174275, "8B 16 8B 82 04 01 00 00 6A 00 8B CE FF D0"),
        ],
    };

    pub const SIZE: usize = 55;

    /// The function for an image loaded at `image`, written at `page`. In: eax = the character, ecx = the inventory, edx = the wield state, which is also on the stack.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        [
            // push esi; mov esi, eax (the character); mov eax, edx; call the slot function
            &h("56 8BF0 8BC2 E8")[..],
            &rel(page.wrapping_add(5), 5, image.wrapping_add(self.slot)),
            // cmp eax, 22; ja done (no slot: -1 or 23); push edi; mov edi, the slot's item
            &h("83F816 7720 57 8B7CC140"),
            // is it a weapon? (virtual call) test al, al; je skip
            &h("8B17 8BCF FF92A8000000 84C0 740C"),
            // hide it: push 0; the virtual visibility function, which removes its argument
            &h("8B17 6A00 8BCF FF9204010000"),
            // skip: pop edi; done: mov eax, esi; pop esi; jmp to the game's function, the stack as it was at the call
            &h("5F 8BC6 5E E9"),
            &rel(page.wrapping_add(50), 5, image.wrapping_add(self.wield)),
        ]
        .concat()
    }

    fn call(&self, image: u32, target: u32) -> Vec<u8> {
        [&h("E8")[..], &rel(image.wrapping_add(self.site), 5, target)].concat()
    }

    /// Checks every place, then writes the function and points the call at it.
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
            return Err("the function could not be written".into());
        }
        if game.write(image.wrapping_add(self.site), &self.call(image, page)) {
            Ok(())
        } else {
            Err("the call could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::patches::log_lock::tests::decodes;

    /// A synthetic exe holding only the checked places, at their real offsets.
    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; 4_200_000];
        for (at, expected) in BuiltInSight::KNOWN.checks {
            let bytes = h(expected);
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
    fn the_checked_function_calls_the_slot_and_wield_functions_at_the_patched_places() {
        let known = BuiltInSight::KNOWN;
        let mut game = game(IMAGE);
        assert_eq!(target(&mut game, known.site), IMAGE + known.wield);
        assert_eq!(target(&mut game, known.checks[0].0 + 9), IMAGE + known.slot);
        // the whole function is checked, the patched call inside it
        assert_eq!(h(known.checks[0].1).len(), 44);
        assert_eq!(known.site, known.checks[0].0 + 37);
    }

    #[test]
    fn on_the_expected_bytes_the_call_points_at_the_function() {
        let known = BuiltInSight::KNOWN;
        // the page above the image, then below it
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            assert_eq!(known.apply(&mut game), Ok(()));
            assert_eq!(
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>(),
                [PAGE, image + known.site]
            );
            assert_eq!(game.writes[0].1, known.code(image, PAGE));
            assert_eq!(game.allocated, BuiltInSight::SIZE);
            assert_eq!(target(&mut game, known.site), PAGE);
        }
    }

    #[test]
    fn any_other_value_at_either_end_of_any_checked_place_writes_nothing() {
        let known = BuiltInSight::KNOWN;
        for (i, (at, expected)) in known.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let at = *at as usize + if last { h(expected).len() - 1 } else { 0 };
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
    fn an_unreadable_game_no_memory_or_a_failed_write_leaves_the_games_call() {
        let known = BuiltInSight::KNOWN;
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
        for (allowed, why) in [
            (0, "the function could not be written"),
            (1, "the call could not be written"),
        ] {
            let mut game = game(IMAGE);
            game.writes_allowed = allowed;
            assert_eq!(known.apply(&mut game), Err(why.into()));
            assert_eq!(game.writes.len(), allowed);
            assert_eq!(target(&mut game, known.site), IMAGE + known.wield);
        }
    }

    #[test]
    fn the_function_hides_a_weapon_in_the_slot_and_jumps_to_the_wield_function() {
        // for an image at 4194304 and a page at 67108864, the two relative fields worked out from those addresses
        assert_eq!(
            BuiltInSight::KNOWN.code(4194304, 67108864),
            h(
                "56 8BF0 8BC2 E8 B6B37FFC 83F816 7720 57 8B7CC140 8B17 8BCF FF92A8000000 84C0 740C 8B17 6A00 8BCF FF9204010000 5F 8BC6 5E E9 E9206FFC"
            )
        );
        assert_eq!(BuiltInSight::KNOWN.code(0, 0).len(), BuiltInSight::SIZE);
    }

    #[test]
    fn the_function_decodes_as_whole_instructions() {
        for (image, page) in [(4194304, 67108864), (134217728, 2097152)] {
            decodes(&BuiltInSight::KNOWN.code(image, page), page);
        }
    }
}
