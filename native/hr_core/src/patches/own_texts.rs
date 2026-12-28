use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The game loads each file of its list of text files into a table of its own and takes a text from the first table that has its key; the list names one file, `Text/client.csv`.
/// The call that starts the walk over that list, just after the list of names was emptied, is pointed at a routine in a page of the game's memory that puts `Text/hr_texts.csv` on the list first and then goes on to what was called,
/// so a text of ours (an archive of the content folder holds the file) is found before the game's own, which is read as before; a file that is not there is skipped by the game.
/// In the original a key found with an empty text ends the search and the player sees the key; the lookup now goes on with the next table instead, so a cell left empty in our file (the text for that language is not changed) shows the game's own.
/// Every value is checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct OwnTexts {
    /// The call that starts the walk over the game's list of text files.
    pub site: u32,
    /// The function `site` calls; the routine goes on there.
    pub begin: u32,
    /// Appends a copy of a string to the list of names.
    pub push_back: u32,
    /// The displacement of the lookup's jump for "there is no table": it leads to the two bytes at `empty`, which are overwritten, and is pointed at the other "not found" exit.
    pub no_table: u32,
    /// The first two bytes reached after a text was found empty.
    pub empty: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl OwnTexts {
    pub const KNOWN: Self = Self {
        site: 6953995,
        begin: 4639136,
        push_back: 510256,
        no_table: 6959573,
        empty: 6959626,
        checks: &[
            // the start of the function that loads the list: the list of names is emptied and the walk over the list's entries is started (`site` is in it)
            (
                6953954,
                "8B 5C 24 7C 8B 43 30 8D 6B 2C 8B F9 8B 4D 00 50 51 8D 44 24 1C 50 8B CD 89 5C 24 28 89 7C 24 2C E8 09 F8 9D FF 8D 44 24 24 E8 90 AD DC FF 8B 30 8B 48",
            ),
            // what `site` calls: its start and its end
            (4639136, "56 8B 77 04 8B 16 3B D6 74 51"),
            (4639227, "89 10 89 78 04 5E C3"),
            // appending a string: its start, the look whether the source is in the list itself, the copy into a slot of 28 bytes and the return that takes the argument
            (510256, "6A FF 68 @8784674 64 A1 00 00 00 00"),
            (
                510293,
                "8B F9 8B 4F 04 8B 74 24 24 3B F1 73 52 8B 07 3B C6 77 4C",
            ),
            (510443, "E8 F0 A9 F8 FF 83 47 04 1C"),
            (510464, "5F 5E 83 C4 14 C2 04 00"),
            // the lookup from where it takes the list of tables to its last return
            (
                6959564,
                "8B 7E 4C 8B 5E 50 3B FB 74 34 8B 37 85 F6 74 17 8D 4C 24 18 51 8D 44 24 20 8B CE E8 64 33 01 00 8B 00 3B 46 04 75 11 83 C7 04 3B FB 75 DC 32 C0 5F 5E 5D 5B 59 C2 08 00 83 78 20 00 75 A9 5F 5E 5D 32 C0 5B 59 C2 08 00",
            ),
        ],
    };

    /// The name the game opens, in its archives by the file name alone.
    pub const NAME: &'static str = "Text/hr_texts.csv";
    /// The routine takes the first 19 bytes of the page; at `STRING` the game's own kind of string (28 bytes: the address of the characters, 12 unused, the length, the room, 4 unused) that names the file at `CHARS`.
    pub const STRING: u32 = 20;
    pub const CHARS: u32 = 48;
    pub const SIZE: usize = Self::CHARS as usize + Self::NAME.len() + 1;

    /// The routine, the string and the name for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // push eax (where `site`'s callee puts its result); push the string; ecx = the list of names (ebp); call the append, which copies the string and removes the argument
        c.extend(h("50 68"));
        c.extend(d(page.wrapping_add(Self::STRING)));
        c.extend(h("8B CD E8"));
        c.extend(rel(
            page.wrapping_add(8),
            5,
            image.wrapping_add(self.push_back),
        ));
        // pop eax; jmp to what was called, which returns to the instruction after `site`
        c.extend(h("58 E9"));
        c.extend(rel(
            page.wrapping_add(14),
            5,
            image.wrapping_add(self.begin),
        ));
        c.extend(h("CC"));
        // the game only reads this string: its copy in the list is the game's own memory
        c.extend(d(page.wrapping_add(Self::CHARS)));
        c.extend([0; 12]);
        c.extend(d(Self::NAME.len() as u32));
        c.extend(d(31));
        c.extend([0; 4]);
        c.extend(Self::NAME.as_bytes());
        c.push(0);
        c
    }

    /// Checks every place, then writes the routine and changes the lookup before the list: nothing is written unless every check passed.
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
        // The order matters. The jump for "no table" goes first: it changes nothing by itself, and the bytes it led to may only be overwritten once it leads elsewhere.
        // The list goes last: our file is only asked with the lookup already changed. With the game's own table alone, which has no empty text, the changed lookup answers as before.
        if !game.write(image.wrapping_add(self.no_table), &[0x24]) {
            return Err("the lookup's jump could not be written".into());
        }
        if !game.write(image.wrapping_add(self.empty), &[0xEB, 0xE7]) {
            return Err("the lookup could not be written".into());
        }
        let site = image.wrapping_add(self.site);
        let mut call = vec![0xE8];
        call.extend(rel(site, 5, page));
        if game.write(site, &call) {
            Ok(())
        } else {
            Err("the call of the routine could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;

    const K: OwnTexts = OwnTexts::KNOWN;
    /// The fake image reaches past the lookup.
    const LENGTH: usize = 6960000;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; LENGTH];
        for (at, expected) in K.checks {
            let e = expect(expected, image);
            memory[*at as usize..][..e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn at(game: &FakeGame, offset: u32, count: usize) -> Vec<u8> {
        game.memory[offset as usize..][..count].to_vec()
    }

    #[test]
    fn the_routine_and_its_string_are_these_bytes_with_the_page_above_or_below_the_image() {
        // image 4194304, page 67108864
        assert_eq!(
            h(
                "50 68 14000004 8BCD E8 23C947FC 58 E9 8DC986FC CC  30000004 000000000000000000000000 11000000 1F000000 00000000  546578742F68725F74657874732E637376 00"
            ),
            K.code(4194304, 67108864)
        );
        // image 134217728, page 67108864
        assert_eq!(
            h(
                "50 68 14000004 8BCD E8 23C90704 58 E9 8DC94604 CC  30000004 000000000000000000000000 11000000 1F000000 00000000  546578742F68725F74657874732E637376 00"
            ),
            K.code(134217728, 67108864)
        );
        assert_eq!(OwnTexts::SIZE, K.code(0, 0).len());
        assert_eq!(17, OwnTexts::NAME.len()); // the 11000000 above; more than 15, so the game reads the characters through the address
    }

    #[test]
    fn the_routine_calls_the_append_and_jumps_to_what_was_called() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let code = K.code(image, page);
            let mut decoder = iced_x86::Decoder::with_ip(
                32,
                &code[..19],
                page as u64,
                iced_x86::DecoderOptions::NONE,
            );
            let mut targets = Vec::new();
            while decoder.can_decode() {
                let i = decoder.decode();
                assert!(!i.is_invalid());
                if i.near_branch_target() != 0 {
                    targets.push((i.near_branch_target() as u32).wrapping_sub(image));
                }
            }
            assert_eq!(19, decoder.position());
            assert_eq!(vec![K.push_back, K.begin], targets);
        }
    }

    #[test]
    fn the_applied_game_calls_the_routine_and_goes_on_past_an_empty_text() {
        let mut g = game(IMAGE);
        assert_eq!(Ok(()), K.apply(&mut g));
        let page = g.page_at;
        // the call now leads to the page
        let call = at(&g, K.site, 5);
        assert_eq!(0xE8, call[0]);
        let target =
            u32::from_le_bytes(call[1..].try_into().unwrap()).wrapping_add(IMAGE + K.site + 5);
        assert_eq!(page, target);
        // the whole lookup: "no table" leads to the exit at 6959610, an empty text to the next table at 6959603
        let lookup = at(&g, 6959564, 72);
        assert_eq!(
            h(
                "8B 7E 4C 8B 5E 50 3B FB 74 24 8B 37 85 F6 74 17 8D 4C 24 18 51 8D 44 24 20 8B CE E8 64 33 01 00 8B 00 3B 46 04 75 11 83 C7 04 3B FB 75 DC 32 C0 5F 5E 5D 5B 59 C2 08 00 83 78 20 00 75 A9 EB E7 5D 32 C0 5B 59 C2 08 00"
            ),
            lookup
        );
        for (from, to) in [(6959572u32, 6959610u32), (6959626, 6959603)] {
            let short = at(&g, from, 2);
            assert_eq!(
                to,
                (from + 2).wrapping_add(i32::from(short[1] as i8) as u32)
            );
        }
        // the lookup is changed before the list: the page, the jump, the two bytes, the call
        let order: Vec<u32> = g.writes.iter().map(|(a, _)| *a).collect();
        assert_eq!(
            vec![page, IMAGE + K.no_table, IMAGE + K.empty, IMAGE + K.site],
            order
        );
    }

    #[test]
    fn a_checked_byte_that_differs_writes_nothing() {
        for (i, (offset, expected)) in K.checks.iter().enumerate() {
            for j in 0..expect(expected, IMAGE).len() {
                let mut g = game(IMAGE);
                g.memory[*offset as usize + j] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", i + 1)),
                    K.apply(&mut g)
                );
                assert!(g.writes.is_empty() && g.allocated == 0);
            }
        }
    }

    #[test]
    fn a_write_that_fails_stops_before_the_next_one() {
        // the writes: page, jump, two bytes, call
        for (fail, why) in [
            "the routine could not be written",
            "the lookup's jump could not be written",
            "the lookup could not be written",
            "the call of the routine could not be written",
        ]
        .into_iter()
        .enumerate()
        {
            let mut g = game(IMAGE);
            g.writes_allowed = fail;
            assert_eq!(Err(why.to_string()), K.apply(&mut g));
            assert_eq!(vec![0xE8, 0x90, 0xAD, 0xDC, 0xFF], at(&g, K.site, 5));
            if fail < 3 {
                assert_eq!(vec![0x5F, 0x5E], at(&g, K.empty, 2));
            }
        }
    }
}
