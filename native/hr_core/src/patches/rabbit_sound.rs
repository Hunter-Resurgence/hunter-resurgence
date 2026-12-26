use crate::game::{Game, Outcome, check_all, d, h, rel};

/// A rabbit's nervous standing animation plays a loud honk where the game before played a quiet stomp, and a flock of snow geese in flight asks for dozens of honks every two seconds.
/// Points the start of the game's function that plays an animal's sounds at a small function: the rabbit's honk is kept for animals with one of the event's behaviour profiles
/// and becomes the stomp from the game's own table of sounds for any other (or any animal that cannot be identified); the goose's flight honk plays one time in 7,
/// counted in the function's own writable page. Every other sound runs the game's code unchanged. Nothing is written unless every check passed.
/// A flying goose asks for its honk about three times a second and the game's sound pool holds only 15 copies of that honk, so flocks cut each other's honks off. 1 in 7 (a prime, so that the goose heard changes through the flock) plays every honk in full
/// for up to about 6 geese; 12 geese or a second flock still lose about a quarter, and a flock over 300 m away stays silent, as without the fix.
/// Each player's game chooses the rabbit's honk or stomp itself, so a guest without the event hears the stomp. The rabbits' own call stays unheard: they have no call animation.
pub struct RabbitSound {
    /// Offset from the image base of the start of the game's function that plays an animal's sounds: its first six bytes become a jump to the function and a filler.
    pub site: u32,
    /// The value the animal's first field is compared with, to know it is the kind of animal that has a behaviour profile.
    pub profile: u32,
    /// The places checked before anything is written, in order (the first is the site): the offset and the expected bytes as hex, `@N` the 4 bytes of the image base plus `N`.
    pub checks: &'static [(u32, &'static str)],
}

impl RabbitSound {
    pub const KNOWN: Self = Self {
        site: 6747264,
        profile: 10909564,
        checks: &[
            // the start of the function (the site's six bytes, then the push of its handler's address and the next instruction, which overwrites eax) and the places in and around it the function relies on
            (
                6747264,
                "55 8B EC 83 E4 F8 6A FF 68 @8952384 64 A1 00 00 00 00",
            ),
            (6747308, "8B F9 89 7C 24 18 8B 57 1C 89 54 24 14 3B 57 20"),
            (6747330, "8B 0A 85 C9"),
            (6747340, "8B 01 8B 49 04 3B C1"),
            (6747360, "8B 75 08 3B 30 74 0C 83 C0 04 3B C1 75 F2"),
            (6747379, "8B 45 0C 8B 48 04"),
            (6747820, "83 C2 14"),
            (6747854, "C2 08 00"),
            // the places the function reaches the animal and the table of sounds through (the first: the dispatcher's loop, the listener call and the code after it, which neither reads what a listener leaves in eax nor keeps anything there: a skipped honk returns early)
            (
                6945691,
                "8B 0F 83 3C A9 00 8D 04 A9 74 0F 8B 08 8B 44 24 3C 8B 11 8B 52 04 50 53 FF D2 45 3B EE 75 E1 80 7B 1B 00 C6 43 1A 00 0F 84 BB 00 00 00 8B 57 04 8B 07",
            ),
            (
                6944776,
                "8D 70 10 38 5C 24 20 74 64 8B 50 0C 8B 44 24 18 89 16",
            ),
            (2510786, "8B 80 6C 12 00 00 8B 50 0C 3B 51 04"),
            (
                2636364,
                "8B 83 6C 12 00 00 8B 40 0C 85 C0 75 08 33 FF 89 7C 24 20 EB 0B 05 4C FF FF FF 89 44 24 20 8B F8 57 89 9F 74 04 00 00",
            ),
            (2392707, "C7 86 B4 00 00 00 @10909564"),
            (
                2631587,
                "8B 86 1C 12 00 00 53 8B 58 04 57 56 32 D2 8B CB E8",
            ),
            (2635882, "8B 44 24 38 8D 50 0C 52 8B 50 08 52"),
            (2614156, "68 @10752268"),
            (2614235, "8D 4F 0C E8"),
            (10752268, "A0 A5 75 A3"),
            (231233, "83 7E 14 10 72 02 8B 36"),
            // the dispatcher's other exit after the listener call (the loop's end): restores its frame and returns, reading nothing a listener leaves in eax
            (
                6945923,
                "8B 4C 24 28 64 89 0D 00 00 00 00 59 5F 5E 5D 5B 83 C4 20 C2 08 00",
            ),
        ],
    };

    /// The size of the function and its count, in bytes.
    pub const SIZE: usize = 212;

    /// The function for an image loaded at `image`, written at the start of a writable page at `page`: `SIZE` bytes, the last four the goose honk's count.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let count = d(page.wrapping_add(208));
        [
            // mov eax, [esp+4] (the sound); mov eax, [eax] (its id); the rabbit's honk: je to its case; not the goose's flight honk: jne to the game's own code
            &h("8B442404 8B00 3D8A6B39B2 742A 3DB6DE2550 7516")[..],
            // the goose's flight honk: lock dec the count; at zero or below play it and start the next round, else ret 8 without playing
            &h("F0FF0D"), &count, &h("7E03 C20800 C705"), &count, &d(7),
            // the game's own first six bytes of the function, then mov eax, the rest of the function; jmp eax
            &h("558BEC83E4F8 B8"), &d(image.wrapping_add(self.site).wrapping_add(6)), &h("FFE0"),
            // the honk's case: mov eax, [esp+8] (the animal); its first field must mark a kind of animal with a behaviour profile, each link tested for null (null: the stomp)
            &h("8B442408 85C0 7456 8B4004 85C0 744F 8138"), &d(image.wrapping_add(self.profile)), &h("7547"),
            // the links on to the profile's name (null: the stomp); a name shorter than 16 characters gets the stomp
            &h("8B80C0030000 85C0 743D 8B801C120000 85C0 7433 8B4004 85C0 742C 83782010 7226 8B400C"),
            // the name's first 16 characters four at a time: a difference gets the stomp, the event's profile jumps back to the game's own code
            &h("8138616E696D 751B 817804616C2E77 7512 81780865726577 7509 81780C6F6C665F 7495"),
            // the stomp: push ebx, esi; walk the game's table of sounds (entries of 20 bytes, each a list of sounds) for the stomp's id, none: the game's own code
            &h("53 56 8B511C 3B5120 7329 8B32 85F6 741A 8B06 3B4604 7313 8B18 85DB 7408 813B3BB5DCC2 740A 83C004 EBE8 83C214 EBD6"),
            // found: mov [esp+12], it (the sound the game plays); pop esi, ebx; jmp back to the game's own first six bytes above
            &h("895C240C 5E 5B E95BFFFFFF"),
            // a filler, then the count (1: the first honk after the start plays)
            &h("CC"), &d(1),
        ]
        .concat()
    }

    /// Checks every place, then writes the function and points the site at it.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let page = game.allocate(Self::SIZE, true);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &self.code(image, page)) {
            return Err("the sound function could not be written".into());
        }
        let site = image.wrapping_add(self.site);
        // jmp to the page, then a filler for the sixth byte
        if game.write(
            site,
            &[&h("E9")[..], &rel(site, 5, page), &h("90")].concat(),
        ) {
            Ok(())
        } else {
            Err("the jump to the sound function could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::{expect, find};
    use crate::patches::goose_call::tests::GOOSE;
    use crate::patches::log_lock::tests::{SYNTHETIC, decodes, le};
    use std::sync::LazyLock;

    /// A synthetic exe: the 20 places below, beside the goose call's places and the log lock's table (all below 400); the first is the site; the rest is zero.
    const RABBIT: RabbitSound = RabbitSound {
        site: 1000,
        profile: 7000,
        checks: &[
            (1000, "55 8B EC 83 E4 F8 6A FF 68 @4000 64 A1 00 00 00 00"),
            (1100, "8B F9 89 7C 24 18"),
            (1200, "8B 0A 85 C9"),
            (1300, "8B 01 8B 49 04 3B C1"),
            (1400, "8B 75 08 3B 30 74 0C"),
            (1500, "8B 45 0C 8B 48 04"),
            (1600, "83 C2 14"),
            (1700, "C2 08 00"),
            (1800, "8B 08 8B 44 24 3C"),
            (1900, "8D 70 10 38 5C 24 20"),
            (2000, "8B 80 6C 12 00 00"),
            (2100, "8B 83 6C 12 00 00 8B 40"),
            (2200, "C7 86 B4 00 00 00 @7000"),
            (2300, "8B 86 1C 12 00 00 53"),
            (2400, "8B 44 24 38 8D 50 0C"),
            (2500, "68 @4100"),
            (2600, "8D 4F 0C E8"),
            (4100, "A0 A5 75 A3"),
            (2700, "83 7E 14 10 72 02 8B 36"),
            (2800, "8B 4C 24 28 64 89 0D"),
        ],
    };

    fn place(memory: &mut [u8], checks: &[(u32, &str)], image: u32) {
        for (at, expected) in checks {
            let bytes = expect(expected, image);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
    }

    fn game(image: u32) -> FakeGame {
        let mut game = crate::patches::goose_call::tests::game(image);
        place(&mut game.memory, RABBIT.checks, image);
        game
    }

    fn known_game() -> FakeGame {
        // past the last checked place
        let mut memory = vec![0u8; 11_000_000];
        place(&mut memory, RabbitSound::KNOWN.checks, IMAGE);
        FakeGame::new(IMAGE, memory)
    }

    fn addresses(game: &FakeGame) -> Vec<u32> {
        game.writes.iter().map(|w| w.0).collect()
    }

    #[test]
    fn the_function_is_the_expected_bytes() {
        // at the image base 4194304 and the page 67108864: the return point (site + 6) is 10941574, the compared value is 15103868 and the count is at 67109072 (the last four bytes)
        assert_eq!(
            RabbitSound::KNOWN.code(4194304, 67108864),
            h(
                "8B4424048B003D8A6B39B2742A3DB6DE25507516F0FF0DD00000047E03C20800C705D000000407000000558BEC83E4F8B886F4A600FFE08B44240885C074568B400485C0744F81387C77E60075478B80C003000085C0743D8B801C12000085C074338B400485C0742C8378201072268B400C\
               8138616E696D751B817804616C2E77751281780865726577750981780C6F6C665F749553568B511C3B512073298B3285F6741A8B063B460473138B1885DB7408813B3BB5DCC2740A83C004EBE883C214EBD6895C240C5E5BE95BFFFFFFCC01000000"
            )
        );
        assert_eq!(RabbitSound::KNOWN.code(0, 0).len(), RabbitSound::SIZE);
        assert_eq!(RabbitSound::SIZE, 212);
        assert_eq!(RabbitSound::KNOWN.checks.len(), 20);
        assert_eq!(RabbitSound::KNOWN.site, RabbitSound::KNOWN.checks[0].0);
    }

    // the image base's values from the checked bytes, the count from the page, every branch to the labels found by their bytes
    #[test]
    fn every_value_follows_the_image_and_the_page_and_every_branch_lands_on_its_label() {
        let known = RabbitSound::KNOWN;
        for (image, page) in [
            (4194304u32, 67108864u32),
            (19070976, 2097152),
            (4194304, 1048576),
            (19070976, 49283072),
        ] {
            let code = known.code(image, page);
            let at = |hex: &str, from: usize| -> usize {
                let found = find(&code[from..], &h(hex), from as u32);
                assert!(!found.is_empty(), "{hex}");
                found[0] as usize
            };
            let dword = |at: usize| u32::from_le_bytes(code[at..at + 4].try_into().unwrap());
            let cell = page + code.len() as u32 - 4;
            let exit = at("558BEC83E4F8B8", 0);
            let honk = at("8B442408", 0);
            assert_eq!(dword(code.len() - 4), 1);
            let dec = at("F0FF0D", 0);
            assert_eq!(dword(dec + 3), cell);
            assert_eq!(code[dec + 7], 0x7E);
            let play = at("C705", 0);
            assert_eq!(dec + 9 + code[dec + 8] as usize, play);
            // the skip removes both arguments, like the handler's own return (check 8)
            assert_eq!(
                code[dec + 9..dec + 12],
                expect(known.checks[7].1, image)[..]
            );
            assert_eq!(dword(play + 2), cell);
            assert_eq!(dword(play + 6), 7);
            assert_eq!(play + 10, exit);
            let rabbit = at("3D8A6B39B274", 0);
            assert_eq!(rabbit + 7 + code[rabbit + 6] as usize, honk);
            let goose = at("3DB6DE255075", 0);
            assert_eq!(goose + 7 + code[goose + 6] as usize, exit);
            assert!(rabbit < goose && goose + 7 == dec);
            let tail = at("81780C6F6C665F74", 0);
            assert_eq!(
                (tail as isize + 9 + code[tail + 8] as i8 as isize) as usize,
                exit
            );
            let back = code.len() - 10;
            assert_eq!(code[back], 0xE9);
            assert_eq!((back as u32 + 5).wrapping_add(dword(back + 1)), exit as u32);
            assert_eq!(dword(exit + 7), image + known.site + 6);
            let profile = at("744F8138", 0) + 4;
            assert_eq!(
                code[profile..profile + 4],
                expect(known.checks[12].1, image)[6..10]
            );
            // the rabbit's case does not depend on the page
            let other = known.code(image, page + 4096);
            assert_eq!(code[exit..code.len() - 5], other[exit..other.len() - 5]);
        }
    }

    #[test]
    fn the_real_table_runs_through_apply_on_an_image_built_from_its_own_checks() {
        let known = RabbitSound::KNOWN;
        let mut game = known_game();
        assert_eq!(known.apply(&mut game), Ok(()));
        assert_eq!(addresses(&game), [PAGE, IMAGE + known.site]);
        assert_eq!(game.writes[0].1, known.code(IMAGE, PAGE));
        assert_eq!(game.allocated, RabbitSound::SIZE);
        assert!(game.last_writable);
    }

    #[test]
    fn on_the_expected_bytes_the_site_jumps_to_the_function_in_a_writable_page() {
        for (image, page) in [
            (IMAGE, PAGE),
            (134217728, PAGE),
            (IMAGE, 1048576),
            (134217728, 2097152),
        ] {
            let mut game = game(image);
            game.page_at = page;
            assert_eq!(RABBIT.apply(&mut game), Ok(()));
            assert_eq!(addresses(&game), [page, image + 1000]);
            assert_eq!(game.writes[0].1, RABBIT.code(image, page));
            assert_eq!(game.allocated, RabbitSound::SIZE);
            assert!(game.last_writable);
            // the count is in the page, where the routine's operands point
            assert_eq!(game.at(page + RabbitSound::SIZE as u32 - 4, 4), le(&[1]));
            let site = game.at(image + 1000, 6);
            assert_eq!(site[0], 0xE9);
            assert_eq!(
                (image + 1005).wrapping_add(u32::from_le_bytes(site[1..5].try_into().unwrap())),
                page
            );
            assert_eq!(site[5], 0x90);
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (i, (at, expected)) in RABBIT.checks.iter().enumerate() {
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
                    RABBIT.apply(&mut game),
                    Err(format!("check {} holds other values", i + 1))
                );
                assert!(game.writes.is_empty());
                assert_eq!(game.allocated, 0);
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        static UNREADABLE: LazyLock<Vec<Vec<(u32, &str)>>> = LazyLock::new(|| {
            (0..RABBIT.checks.len())
                .map(|i| {
                    RABBIT
                        .checks
                        .iter()
                        .enumerate()
                        .map(|(j, c)| if i == j { (8190, "00 00 00 00") } else { *c })
                        .collect()
                })
                .collect()
        });
        for n in 1..=RABBIT.checks.len() {
            let patch = RabbitSound {
                checks: &UNREADABLE[n - 1],
                ..RABBIT
            };
            let mut game = game(IMAGE);
            assert_eq!(
                patch.apply(&mut game),
                Err(format!("check {n} could not be read"))
            );
            assert!(game.writes.is_empty());
            assert_eq!(game.allocated, 0);
        }
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            RABBIT.apply(&mut unknown_image),
            Err("the game's memory could not be read".into())
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn no_memory_a_failed_function_write_and_a_failed_jump_write_are_reported() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_write = game(IMAGE);
        no_write.writes_allowed = 0;
        for (mut game, why) in [
            (no_page, "no memory could be allocated in the game"),
            (no_write, "the sound function could not be written"),
        ] {
            assert_eq!(RABBIT.apply(&mut game), Err(why.into()));
            assert!(game.writes.is_empty());
            assert_eq!(game.allocated, RabbitSound::SIZE);
        }
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1;
        let site = no_jump.at(IMAGE + 1000, 6);
        assert_eq!(
            RABBIT.apply(&mut no_jump),
            Err("the jump to the sound function could not be written".into())
        );
        assert_eq!(addresses(&no_jump), [PAGE]);
        assert_eq!(no_jump.writes[0].1, RABBIT.code(IMAGE, PAGE));
        assert_eq!(no_jump.at(IMAGE + 1000, 6), site);
    }

    #[test]
    fn each_of_the_three_patches_is_applied_when_another_refuses() {
        let writes = [
            [PAGE, IMAGE + 100],
            [PAGE, IMAGE + 1000],
            [PAGE, IMAGE + 68],
        ];
        // the goose call's registration function, the site, the log writer's table
        let breaks = [300, 1000, 65];
        for refused in 0..3 {
            let mut game = game(IMAGE);
            game.memory[breaks[refused]] = game.memory[breaks[refused]].wrapping_add(1);
            let outcomes = [
                GOOSE.apply(&mut game),
                RABBIT.apply(&mut game),
                SYNTHETIC.apply(&mut game),
            ];
            let expected: Vec<u32> = writes
                .iter()
                .enumerate()
                .filter(|(i, _)| *i != refused)
                .flat_map(|(_, w)| *w)
                .collect();
            assert_eq!(addresses(&game), expected);
            for (i, outcome) in outcomes.iter().enumerate() {
                assert_eq!(outcome.is_ok(), i != refused);
            }
        }
    }

    #[test]
    fn the_function_decodes_as_whole_instructions() {
        for (image, page) in [(4194304, 67108864), (134217728, 2097152)] {
            decodes(
                &RabbitSound::KNOWN.code(image, page)[..RabbitSound::SIZE - 4],
                page,
            );
        }
    }
}
