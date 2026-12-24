use crate::game::{Game, Outcome, check_all, d, h};

/// In a multiplayer hunt the line that tells the other players that a player fired at an animal names the weapon in the shooter's language, not the reader's: the reader's game takes the name from the shooter's item list, as the shooter's game sent it.
/// The game's request for that name is pointed at a routine in a page of the game's memory, which asks the same item list for the item's number and hands back the name the reader's own item texts give it.
/// When the number is not in the reader's texts, its name there is empty, or the reader's game has no item texts, the routine makes the game's own request, so the line shows the shooter's name as before.
/// A position past the end of another player's list (his game added items and did not announce them, see `box_announce`) is not asked for at all: both lookups would read past the end, so the routine hands back an empty name.
/// The routine keeps the registers and the stack the game relies on and only reads the game's memory; its one absolute address and its jump back are computed from the image base and the page.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct ShotWeaponName {
    pub site: u32,
    pub back: u32,
    pub item_texts: u32,
    /// The function table of another player's item list; its records' start and end are at `+18h` and `+1Ch`.
    pub remote_list: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl ShotWeaponName {
    pub const KNOWN: Self = Self {
        site: 1357366,
        back: 1357376,
        item_texts: 16311796,
        remote_list: 10821140,
        checks: &[
            // the code that builds the line, with the replaced bytes
            (
                1357336,
                "8B 4D 00 8B 01 8B 50 14 C7 44 24 40 0F 00 00 00 89 5C 24 3C 88 5C 24 2C FF D2 8B 4C 24 18 8B 10 8B 52 40 51 8B C8 FF D2 89 44 24 18",
            ),
            // the only caller
            (1331329, "8B 4D 10 53 E8 F6 63 00 00"),
            // where a remote player gets its item list
            (10883468, "@1319072"),
            (
                1319072,
                "8D 81 FC 1B 00 00 85 C0 74 07 8D 81 44 1C 00 00 C3 33 C0 C3",
            ),
            // where the local player gets its item list, and the pointer to the item texts
            (10882656, "@1861872"),
            (1861872, "A1 @16311796 85 C0 74 04 83 C0 54 C3 33 C0 C3"),
            // the number and name functions of both kinds of item list
            (10821148, "@854608"),
            (10821204, "@853808"),
            (10832804, "@863584"),
            (10832860, "@863696"),
            (
                854608,
                "8B 44 24 04 8B 49 18 69 C0 EC 00 00 00 8B 04 08 C2 04 00",
            ),
            (
                853808,
                "8B 44 24 04 8B 49 18 69 C0 EC 00 00 00 8D 44 08 3C C2 04 00",
            ),
            (
                863584,
                "8B 44 24 04 8B 49 54 69 C0 E0 00 00 00 8B 04 08 C2 04 00",
            ),
            (
                863696,
                "8B 44 24 04 8B 49 54 69 C0 E0 00 00 00 8B 84 08 AC 00 00 00 83 C0 24 C2 04 00",
            ),
            // how the game's own lookup of an item's name reaches the item texts, their table and an entry's name
            (863855, "8B 3D @16311796 85 FF 75 0D"),
            (863887, "8D 8F C8 00 00 00"),
            (863902, "8B 00 3B 87 CC 00 00 00"),
            (864063, "8D 46 04"),
            // the table's own search and how it gives an entry
            (
                1217376,
                "51 53 8B 5C 24 0C 56 8B F1 8B 56 04 8B 4A 04 80 79 4D 00 75 18 57 8B 3B 39 79 0C 7D 05 8B 49 08 EB 04 8B D1 8B 09 80 79 4D 00 74 EC",
            ),
            (1217326, "8D 47 10"),
            // the replaced bytes once more, as the last place checked (the first check holds them too)
            (1357366, "8B 10 8B 52 40 51 8B C8 FF D2"),
        ],
    };

    /// The size of the routine and the empty name behind it, the whole page.
    pub const SIZE: usize = Self::CODE + Self::EMPTY;
    const CODE: usize = 127;
    /// The game's empty string: 16 bytes of text, its length 0 and its capacity 15.
    const EMPTY: usize = 24;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // another player's list: a position past its end (times the record size, unsigned, an overflow counting as past it) gets the empty name
        c.extend(h("53 56 57 8BF0 8BF9 813E"));
        c.extend(d(image.wrapping_add(self.remote_list)));
        c.extend(h("7519 8B461C 2B4618 69D7EC000000 7004 39C2 7207 B8"));
        c.extend(d(page.wrapping_add(Self::CODE as u32)));
        c.push(0xEB);
        c.push(0x4F);
        // ask the item list for the item's number
        c.extend(h("57 8BCE 8B06 FF5008"));
        // look it up in the reader's item texts; with no texts, go to the game's own request
        c.extend(h("8B0D"));
        c.extend(d(image.wrapping_add(self.item_texts)));
        c.extend(h("85C9 7435 8B99CC000000 8BD3 8B4B04 80794D00 7510 39410C 7D05 8B4908 EBF0 8BD1 8B09 EBEA"));
        // no entry, another number or an empty name: the game's own request; else the entry's name
        c.extend(h(
            "3BD3 7410 3B420C 750B 837A2400 7405 8D4214 EB08 57 8BCE 8B06 FF5040",
        ));
        // go on in the game's code
        c.extend(h("5F 5E 5B E9"));
        c.extend(d(image
            .wrapping_add(self.back)
            .wrapping_sub(page.wrapping_add(Self::CODE as u32))));
        c.extend(h("00000000000000000000000000000000 00000000 0F000000"));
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
        // after the routine, in one write: jmp to the page, then five filler bytes
        let site = image.wrapping_add(self.site);
        let mut jump = h("E9");
        jump.extend(d(page.wrapping_sub(site.wrapping_add(5))));
        jump.extend(h("9090909090"));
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
    use crate::game::expect;

    // the routine without its two image- and page-dependent fields: the bytes before the first, and those between the two
    const HEAD: &str = "535657 8BF0 8BF9 813E";
    // between the table of the other players' lists and the empty name's address, and from there to the item texts
    const GUARD: &str = "7519 8B461C 2B4618 69D7EC000000 7004 39C2 7207 B8";
    const ASK: &str = "EB4F 57 8BCE 8B06 FF5008 8B0D";
    const MIDDLE: &str = "85C9 7435 8B99CC000000 8BD3 8B4B04 80794D00 7510 39410C 7D05 8B4908 EBF0 8BD1 8B09 EBEA 3BD3 7410 3B420C 750B 837A2400 7405 8D4214 EB08 57 8BCE 8B06 FF5040 5F 5E 5B E9";

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 11_000_000];
        for (at, expected) in ShotWeaponName::KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_routine_is_the_expected_bytes_and_its_two_fields_come_from_the_checked_input_at_any_base()
     {
        let known = ShotWeaponName::KNOWN;
        for (image, page) in [
            (4194304, 83886080),
            (134217728, 134152192),
            (4194304, 268435456),
            (134217728, 67108864),
        ] {
            let code = known.code(image, page);
            assert_eq!(ShotWeaponName::SIZE, code.len());
            assert_eq!(h(HEAD), code[..9]);
            assert_eq!(d(image.wrapping_add(known.remote_list)), code[9..13]);
            assert_eq!(h(GUARD), code[13..34]);
            assert_eq!(d(page.wrapping_add(127)), code[34..38]);
            assert_eq!(h(ASK), code[38..50]);
            assert_eq!(h(MIDDLE), code[54..123]);
            assert_eq!(expect(known.checks[5].1, image)[1..5], code[50..54]);
            // the empty name behind the routine: no text, length 0, capacity 15
            let mut empty = vec![0; 20];
            empty.extend(d(15));
            assert_eq!(empty, code[127..]);
            let (at, expected) = known.checks[0];
            let line = h(expected);
            let replaced = h(known.checks[known.checks.len() - 1].1);
            let index = line
                .windows(replaced.len())
                .position(|w| w == replaced)
                .unwrap();
            let after = at + (index + replaced.len()) as u32;
            assert_eq!(
                image.wrapping_add(after),
                page.wrapping_add(127).wrapping_add(u32_at(&code, 123))
            );
        }
    }

    #[test]
    fn the_routine_decodes_to_valid_instructions_ending_at_its_end() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let code = ShotWeaponName::KNOWN.code(image, page);
            let routine = &code[..127];
            let mut decoder = iced_x86::Decoder::with_ip(
                32,
                routine,
                page as u64,
                iced_x86::DecoderOptions::NONE,
            );
            let mut starts = Vec::new();
            let mut targets = Vec::new();
            while decoder.can_decode() {
                let i = decoder.decode();
                assert!(!i.is_invalid());
                starts.push(i.ip());
                if i.op0_kind() == iced_x86::OpKind::NearBranch32 {
                    targets.push(i.near_branch_target());
                }
            }
            assert_eq!(routine.len(), decoder.position());
            // every jump inside the page lands on an instruction (the last one leaves for the game)
            targets.retain(|t| (page as u64..page as u64 + 127).contains(t));
            assert!(targets.iter().all(|t| starts.contains(t)));
            // a position past the end jumps to the registers' restore, over both lookups
            assert!(targets.contains(&(page as u64 + 119)));
        }
    }

    #[test]
    fn a_position_past_the_end_of_another_players_list_takes_the_empty_name_and_one_inside_is_looked_up()
     {
        use iced_x86::{Decoder, DecoderOptions, Mnemonic, Register};
        let code = ShotWeaponName::KNOWN.code(IMAGE, PAGE);
        // the guard from its first instruction to the first of the lookups: where it goes, and what it leaves in `eax`
        let run = |remote: bool, position: u32, count: u32| {
            let mut decoder = Decoder::with_ip(32, &code, PAGE as u64, DecoderOptions::NONE);
            let (mut eax, mut edx) = (0u32, 0u32);
            let (mut equal, mut below, mut overflow) = (false, false, false);
            let mut at = 7;
            loop {
                decoder.set_position(at).unwrap();
                decoder.set_ip(PAGE as u64 + at as u64);
                let i = decoder.decode();
                at += i.len();
                let taken = match i.mnemonic() {
                    Mnemonic::Cmp if i.op0_register() == Register::EDX => {
                        below = edx < eax;
                        false
                    }
                    Mnemonic::Cmp => {
                        equal = remote;
                        false
                    }
                    Mnemonic::Mov if i.op1_kind() == iced_x86::OpKind::Memory => {
                        // the records' end; the start is taken off next
                        eax = count * 0xEC;
                        false
                    }
                    Mnemonic::Mov => {
                        eax = i.immediate32();
                        false
                    }
                    Mnemonic::Sub => false,
                    Mnemonic::Imul => {
                        let (product, o) = (position as i32).overflowing_mul(0xEC);
                        edx = product as u32;
                        overflow = o;
                        false
                    }
                    Mnemonic::Jne => !equal,
                    Mnemonic::Jo => overflow,
                    Mnemonic::Jb => below,
                    Mnemonic::Jmp => return (i.near_branch_target() as u32 - PAGE, Some(eax)),
                    Mnemonic::Push => return (at as u32 - 1, None),
                    _ => panic!("{i}"),
                };
                if taken {
                    at = (i.near_branch_target() as u32 - PAGE) as usize;
                }
            }
        };
        for position in [20, 498, u32::MAX, 0x0100_0000] {
            assert_eq!(
                (119, Some(PAGE + 127)),
                run(true, position, 20),
                "{position}"
            );
        }
        for position in [0, 19] {
            assert_eq!((40, None), run(true, position, 20), "{position}");
        }
        // the player's own list is not measured
        assert_eq!((40, None), run(false, 498, 20));
    }

    #[test]
    fn the_real_offsets_are_where_the_checked_bytes_show_them() {
        let known = ShotWeaponName::KNOWN;
        let (at, expected) = known.checks[0];
        let line = h(expected);
        assert_eq!(
            h("8B 10 8B 52 40 51 8B C8 FF D2"),
            line[(known.site - at) as usize..][..10]
        );
        assert_eq!(h("89 44 24 18"), line[(known.back - at) as usize..]);
        assert_eq!(known.site + 10, known.back);
        let last = known.checks[known.checks.len() - 1];
        assert_eq!(known.site, last.0);
        assert_eq!(h("8B 10 8B 52 40 51 8B C8 FF D2"), h(last.1));
        let texts = expect(&format!("@{}", known.item_texts), IMAGE);
        assert_eq!(texts, expect(known.checks[5].1, IMAGE)[1..5]);
        assert_eq!(texts, expect(known.checks[14].1, IMAGE)[2..6]);
        assert_eq!(texts, known.code(IMAGE, PAGE)[50..54]);
        // the table of the other players' lists holds the number and name functions checked above
        assert_eq!(known.remote_list + 8, known.checks[6].0);
        assert_eq!(known.remote_list + 64, known.checks[7].0);
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_ten_site_bytes_in_one_write()
    {
        for image in [IMAGE, 134217728] {
            let known = ShotWeaponName::KNOWN;
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + known.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(ShotWeaponName::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(known.code(image, PAGE), game.writes[0].1);
            let jump = &game.writes[1].1;
            assert_eq!(10, jump.len());
            assert_eq!(233, jump[0]);
            assert_eq!(PAGE, (image + known.site + 5).wrapping_add(u32_at(jump, 1)));
            assert_eq!(h("9090909090"), jump[5..]);
            let site = known.site as usize;
            for (i, b) in before.iter().enumerate() {
                if i < site || i >= site + 10 {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        let checks = ShotWeaponName::KNOWN.checks;
        for n in 1..=checks.len() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let (at, expected) = checks[n - 1];
                let changed = at
                    + if last {
                        expect(expected, IMAGE).len() as u32 - 1
                    } else {
                        0
                    };
                game.memory[changed as usize] = game.memory[changed as usize].wrapping_add(1);
                // the first check that covers the byte reports it (the last check repeats bytes the first one holds)
                let first = 1 + checks
                    .iter()
                    .position(|(a, e)| *a <= changed && changed < a + expect(e, IMAGE).len() as u32)
                    .unwrap();
                assert_eq!(
                    Err(format!("check {first} holds other values")),
                    ShotWeaponName::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn an_image_built_for_another_base_is_refused() {
        // the checked absolute values are those of the image base the game reports: bytes for another base hold other values
        let mut game = FakeGame::new(134217728, game(IMAGE).memory);
        assert_eq!(
            Err("check 3 holds other values".into()),
            ShotWeaponName::KNOWN.apply(&mut game)
        );
        assert!(game.writes.is_empty());
    }

    #[test]
    fn another_exe_and_an_unreadable_image_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; 11_000_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            ShotWeaponName::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        assert_eq!(0, other.allocated);
        let mut too_short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            ShotWeaponName::KNOWN.apply(&mut too_short)
        );
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            ShotWeaponName::KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let at = IMAGE + ShotWeaponName::KNOWN.site;
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1;
        for (game, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut no_jump, "the jump to the routine could not be written"),
        ] {
            let site = game.at(at, 10);
            assert_eq!(Err(why.to_string()), ShotWeaponName::KNOWN.apply(game));
            assert_eq!(site, game.at(at, 10));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        // a failed final write leaves the routine present but not activated
        assert_eq!(
            vec![PAGE],
            no_jump.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
        assert_eq!(
            ShotWeaponName::KNOWN.code(IMAGE, PAGE),
            no_jump.page_memory[..ShotWeaponName::SIZE]
        );
    }
}
