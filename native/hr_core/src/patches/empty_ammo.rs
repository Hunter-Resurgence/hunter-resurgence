use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The game could close at the moment of a shot: a weapon with rounds loaded and nothing in its ammunition slot (the backpack page can move a loaded weapon to another weapon slot without its ammunition) fires, and the game counts the shot on the ammunition item that is not there.
/// The start of the weapon's firing function is pointed at a routine in a page of the game's memory: when the weapon has rounds and no ammunition item, and the game counts ammunition here, it sets the loaded rounds to 0 and takes the game's own way for an empty weapon (the click; the weapon has to be reloaded).
/// The game does not count ammunition in a practice zone or in a training mission with unlimited ammunition: there the shot goes on as before. After the last round the game moves the ammunition item to the lodge, also in those places; a second routine leaves that move out when there is no item.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct EmptyAmmo {
    /// The test for an empty magazine at the start of the firing function.
    pub site: u32,
    /// Where the game goes for an empty weapon, and where for a shot.
    pub empty: u32,
    pub fire: u32,
    /// The magazine's ammunition item, -1 for none.
    pub ammo_item: u32,
    /// The running scenario's player settings, null for none.
    pub player_spawn: u32,
    /// The pointers to the game's character manager and scenario manager.
    pub characters: u32,
    pub scenarios: u32,
    /// After the last round: where the item to move is taken, where the move goes on and where it ends.
    pub move_site: u32,
    pub move_on: u32,
    pub move_end: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl EmptyAmmo {
    pub const KNOWN: Self = Self {
        site: 1090056,
        empty: 1090066,
        fire: 1090119,
        ammo_item: 1107200,
        player_spawn: 81904,
        characters: 16311816,
        scenarios: 16311864,
        move_site: 1091301,
        move_on: 1091306,
        move_end: 1091324,
        checks: &[
            // the start of the firing function, the site in it
            (
                1090021,
                "8B AC 24 9C 00 00 00 8B 85 70 01 00 00 8B F9 8B 8D 74 01 00 00 8B 0C 81 8A 41 16 89 7C 24 24 89 4C 24 14 84 C0 74 3B 80 79 14 00 75 35 8B 95 5C 01 00 00",
            ),
            (1090119, "8B 35 @16312304 33 DB 3B F3"),
            // how the game finds the local player
            (
                1090462,
                "A1 @16311816 33 F6 3B C6 75 0D 68 @10762532 E8 ED 57 38 00 83 C4 04 8B 48 58 3B 48 5C 74 04 8B C1 EB 2E",
            ),
            (1090544, "8B 38"),
            // the game's own test of whether ammunition is counted, and the count
            (
                1090651,
                "8B 87 D8 12 00 00 8B D0 C1 EA 02 F6 C2 01 0F 85 81 00 00 00 8B C8 C1 E9 04 F6 C1 01 75 77 8B D0 C1 EA 03 F6 C2 01 75 6D 8B C8 C1 E9 06 F6 C1 01 75 63 C1 E8 09 A8 01 75 5C 8B 0D @16311864 39 B1 68 01 00 00 74 1D E8 49 9B F0 FF 85 C0 74 14 8B 0D @16311864 E8 3A 9B F0 FF 80 B8 FF 00 00 00 00 75 31",
            ),
            (
                1090751,
                "8B 95 70 01 00 00 8B 85 74 01 00 00 8B 0C 90 8B BD 10 01 00 00 6A 01 E8 25 40 00 00 8B 0D @16311796 51 8B CF 8B D0 E8 65 A6 FC FF",
            ),
            // the two functions the routine calls
            (1107200, "8B 41 54 85 C0 0F 84 B1 00 00 00"),
            (81904, "8B 81 84 00 00 00 83 EC 0C 56 57 85 C0"),
            // the move to the lodge after the last round
            (
                1091256,
                "0F B6 4B 14 2B C1 75 3C 8B CB E8 59 D2 FE FF 8B 0D @16311796 8B 51 54 83 C1 54 50 8B 42 18 FF D0 8B 0D @16311796 8B 51 54 83 C1 54 8B F0 8B 42 38 6A 00 56 FF D0 8B 15 @16311796 8B C6 E8 24 A0 FC FF 8B AD 50 01 00 00",
            ),
        ],
    };

    /// The size of both routines, the whole page.
    pub const SIZE: usize = 132;
    /// Where in the page the second routine starts.
    pub const MOVE_ENTRY: u32 = 112;

    /// The routines for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let at = |offset: u32| image.wrapping_add(offset);
        let mut c = Vec::with_capacity(Self::SIZE);
        // the shot (al: the magazine's size, ecx: the magazine). No magazine: go on; no round: the click; an ammunition item (-1 is none): go on
        c.extend(h("84C0 7464 807914 00 7459 51 E8"));
        c.extend(rel(
            page.wrapping_add(c.len() as u32 - 1),
            5,
            at(self.ammo_item),
        ));
        c.extend(h("59 83F8FF 7552"));
        // no item. The local player, as the game finds him; in a practice zone ammunition is not counted
        c.push(0xA1);
        c.extend(d(at(self.characters)));
        c.extend(h(
            "85C0 7449 8B5058 3B505C 7441 8B12 F782D8120000 5C020000 7533",
        ));
        // nor in a training mission with unlimited ammunition
        c.push(0xA1);
        c.extend(d(at(self.scenarios)));
        c.extend(h("85C0 741F 83B86801000000 7416 51 8BC8 E8"));
        c.extend(rel(
            page.wrapping_add(c.len() as u32 - 1),
            5,
            at(self.player_spawn),
        ));
        c.extend(h("59 85C0 7409 80B8FF000000 00 750B"));
        // the rounds loaded and last reloaded become 0, then the click; or the shot
        c.extend(h("66C741140000 E9"));
        c.extend(rel(
            page.wrapping_add(c.len() as u32 - 1),
            5,
            at(self.empty),
        ));
        c.push(0xE9);
        c.extend(rel(page.wrapping_add(c.len() as u32 - 1), 5, at(self.fire)));
        c.resize(Self::MOVE_ENTRY as usize, 0xCC);
        // after the last round (eax: the item to move): none, leave the move out; else the replaced instructions and on
        c.extend(h("83F8FF 740A 8BF0 8B4238 E9"));
        c.extend(rel(
            page.wrapping_add(c.len() as u32 - 1),
            5,
            at(self.move_on),
        ));
        c.push(0xE9);
        c.extend(rel(
            page.wrapping_add(c.len() as u32 - 1),
            5,
            at(self.move_end),
        ));
        c
    }

    /// Checks every place, then writes the routines and points both sites at them; nothing is written unless every check passed.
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
        // after the routines, one write for each site; each works without the other: jmp to the page, the rest of the replaced bytes filled
        for (site, size, routine) in [
            (self.site, 10, page),
            (self.move_site, 5, page.wrapping_add(Self::MOVE_ENTRY)),
        ] {
            let site = image.wrapping_add(site);
            let mut jump = vec![0xE9];
            jump.extend(d(routine.wrapping_sub(site.wrapping_add(5))));
            jump.resize(size, 0x90);
            if !game.write(site, &jump) {
                return Err("the jump to the routine could not be written".into());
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
    use iced_x86::{Instruction, Mnemonic};

    const KNOWN: EmptyAmmo = EmptyAmmo::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 1_200_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn decode(code: &[u8], at: u32) -> Vec<Instruction> {
        let mut decoder =
            iced_x86::Decoder::with_ip(32, code, at as u64, iced_x86::DecoderOptions::NONE);
        let mut out = Vec::new();
        while decoder.can_decode() {
            let i = decoder.decode();
            assert!(!i.is_invalid());
            out.push(i);
        }
        out
    }

    fn bytes_at(offset: u32, count: usize) -> Vec<u8> {
        let (at, expected) = KNOWN
            .checks
            .iter()
            .find(|(at, expected)| {
                *at <= offset && offset + count as u32 <= *at + expect(expected, 0).len() as u32
            })
            .unwrap();
        expect(expected, 0)[(offset - at) as usize..][..count].to_vec()
    }

    #[test]
    fn the_routines_are_the_expected_bytes_at_any_base() {
        // the image at the usual base and elsewhere, the page above and below it
        for (image, page) in [
            (IMAGE, PAGE),
            (134_217_728, PAGE),
            (IMAGE, 268_435_456),
            (268_435_456, 1_048_576),
        ] {
            let code = KNOWN.code(image, page);
            assert_eq!(EmptyAmmo::SIZE, code.len());
            let mut want = h(
                "84C0 7464 80791400 7459 51 E8 00000000 59 83F8FF 7552 A1 00000000 85C0 7449 8B5058 3B505C 7441 8B12 F782D8120000 5C020000 7533 \
                 A1 00000000 85C0 741F 83B86801000000 7416 51 8BC8 E8 00000000 59 85C0 7409 80B8FF00000000 750B 66C741140000 E9 00000000 E9 00000000 \
                 CCCCCC 83F8FF 740A 8BF0 8B4238 E9 00000000 E9 00000000",
            );
            // the fields that depend on the base
            for field in [12, 23, 54, 75, 100, 105, 123, 128] {
                want[field..field + 4].copy_from_slice(&code[field..field + 4]);
            }
            assert_eq!(want, code);
            let absolute: Vec<u32> = [23, 54]
                .iter()
                .map(|at| u32::from_le_bytes(code[*at..at + 4].try_into().unwrap()))
                .collect();
            assert_eq!(
                vec![image + KNOWN.characters, image + KNOWN.scenarios],
                absolute
            );
        }
    }

    #[test]
    fn every_jump_and_call_of_the_routines_lands_where_it_should() {
        for (image, page) in [(IMAGE, PAGE), (268_435_456, 1_048_576)] {
            let code = KNOWN.code(image, page);
            let (shot, rest) = code.split_at(109);
            let mut all = decode(shot, page);
            all.extend(decode(&rest[3..], page + EmptyAmmo::MOVE_ENTRY));
            let starts: Vec<u32> = all.iter().map(|i| i.ip32()).collect();
            let (mut inside, mut outside) = (Vec::new(), Vec::new());
            for i in all.iter().filter(|i| {
                [Mnemonic::Call, Mnemonic::Jmp, Mnemonic::Je, Mnemonic::Jne].contains(&i.mnemonic())
            }) {
                let to = i.near_branch32();
                if i.mnemonic() == Mnemonic::Call || i.mnemonic() == Mnemonic::Jmp {
                    outside.push(to - image);
                } else {
                    assert!(starts.contains(&to));
                    inside.push(to - page);
                }
            }
            assert_eq!(
                vec![
                    KNOWN.ammo_item,
                    KNOWN.player_spawn,
                    KNOWN.empty,
                    KNOWN.fire,
                    KNOWN.move_on,
                    KNOWN.move_end
                ],
                outside
            );
            // 104: the shot; 93: the rounds become 0; 99: the click; 127: the move is left out
            assert_eq!(
                vec![104, 99, 104, 104, 104, 104, 93, 93, 93, 104, 127],
                inside
            );
        }
    }

    #[test]
    fn the_places_the_routine_returns_to_are_the_ones_the_game_jumps_to() {
        let branch =
            |from: u32, count: usize| decode(&bytes_at(from, count), from)[0].near_branch32();
        // the site's own two jumps go to the shot, and it falls through to the click
        assert_eq!(KNOWN.fire, branch(KNOWN.site + 2, 2));
        assert_eq!(KNOWN.fire, branch(KNOWN.site + 8, 2));
        assert_eq!(KNOWN.empty, KNOWN.site + 10);
        // the game's own jump past the move ends where the routine ends it
        assert_eq!(KNOWN.move_end, branch(1_091_262, 2));
        assert_eq!(KNOWN.move_on, KNOWN.move_site + 5);
        assert_eq!(h("8BF0 8B4238"), bytes_at(KNOWN.move_site, 5));
    }

    #[test]
    fn the_page_is_written_first_and_then_the_two_sites() {
        for image in [IMAGE, 134_217_728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + KNOWN.site, image + KNOWN.move_site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(EmptyAmmo::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(KNOWN.code(image, PAGE), game.writes[0].1);
            for (write, site, size, entry) in [
                (1, KNOWN.site, 10, PAGE),
                (2, KNOWN.move_site, 5, PAGE + EmptyAmmo::MOVE_ENTRY),
            ] {
                let bytes = &game.writes[write].1;
                assert_eq!(size, bytes.len());
                assert!(bytes[5..].iter().all(|b| *b == 0x90));
                let jump = decode(&bytes[..5], image + site)[0];
                assert_eq!(Mnemonic::Jmp, jump.mnemonic());
                assert_eq!(entry, jump.near_branch32());
            }
            for (i, b) in before.iter().enumerate() {
                let written = [(KNOWN.site, 10), (KNOWN.move_site, 5)]
                    .iter()
                    .any(|(s, n)| (*s as usize..*s as usize + n).contains(&i));
                if !written {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for n in 1..=KNOWN.checks.len() {
            let (at, expected) = KNOWN.checks[n - 1];
            for i in 0..expect(expected, IMAGE).len() {
                let mut game = game(IMAGE);
                let i = at as usize + i;
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".into()),
            KNOWN.apply(&mut no_page)
        );
        assert!(no_page.writes.is_empty());
        for (allowed, why) in [
            (0, "the routine could not be written"),
            (1, "the jump to the routine could not be written"),
            (2, "the jump to the routine could not be written"),
        ] {
            let mut game = game(IMAGE);
            game.writes_allowed = allowed;
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut game));
            assert_eq!(h("8B F0 8B 42 38"), game.at(IMAGE + KNOWN.move_site, 5));
        }
    }
}
