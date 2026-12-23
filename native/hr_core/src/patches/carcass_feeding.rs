use crate::game::{Game, Outcome, check_all, d, h};

/// Only the wolf ate at a carcass: the game's whole scavenging behaviour compares the animal's species with the wolf's at four places (getting hungry at a food area, walking up to the body, getting a rank in the group,
/// and walking to the food area from far away). The wolverine of a content package is a scavenger too.
/// The same six bytes at each place (load the species number, make it an id, compare it with the wolf's) are replaced by a call to one routine in a page of the game's memory, which does the same and also answers "equal"
/// for the wolverine. For every other species the registers and flags stay as they were. The routine holds no address, so it is the same for any base.
///
/// With the carcasses of a content package two more places of the game need a guard, changed in place. The game keeps a count of the bodies, read from its own content file, and a list of them; on a guest the list holds what
/// the host sent. So a guest whose count is larger than the list crashed: freeing the bodies on leaving the hunt and searching the nearest body both walked the list by the count. Both now stop at the end of the list, and
/// the meal that finds no body ends.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct CarcassFeeding {
    pub sites: [u32; 4],
    /// The loop that frees the bodies: its head, then [`Self::KEPT`] bytes left as they are, then its tail.
    pub free: u32,
    /// The pieces of the search for the nearest body, each safe without the others.
    pub search: [(u32, &'static str); 3],
    pub checks: &'static [(u32, &'static str)],
}

impl CarcassFeeding {
    pub const KNOWN: Self = Self {
        sites: [3999332, 3881430, 2536288, 2483083],
        free: 2654077,
        search: [
            (2660229, "8B 72 14 3B 72 18 73 5A 90 90 90"),
            (2660319, "3B 72 18 90 90 90"),
            (3805220, "8B F0 85 C0 74 0F 8B 86 6C 12 00 00 85 C0 74 05"),
        ],
        checks: &[
            (
                3999321,
                "85 C0 74 05 8B 40 04 EB 02 33 C0 8B 00 48 83 F8 24 0F 94 44 24 16",
            ),
            (
                3881419,
                "85 C0 74 05 8B 40 04 EB 02 33 C0 8B 00 48 83 F8 24 0F 85 D7 00 00 00",
            ),
            (2536285, "8B 45 04 8B 00 48 83 F8 24 75 13"),
            (
                2483072,
                "85 C0 74 05 8B 40 04 EB 02 33 C0 8B 00 48 83 F8 24 75 52",
            ),
            (
                2654065,
                "33 FF C7 44 24 28 04 00 00 00 33 ED 39 BB D4 00 00 00 76 30 8B 43 14 8B 34 A8 3B F7 74 1D",
            ),
            (
                2654122,
                "33 FF 45 3B AB D4 00 00 00 72 D0 8B 4B 18 8B 73 14",
            ),
            (
                2660225,
                "33 C9 53 56 39 8A D4 00 00 00 76 5A 8B 72 14 8B 06 8B 00",
            ),
            (
                2660315,
                "41 83 C6 04 3B 8A D4 00 00 00 72 A9 8B 82 DC 00 00 00 83 F8 FF",
            ),
            (
                3805211,
                "8D 7C 24 4C E8 4C 87 EE FF 8B F0 8B 86 6C 12 00 00 85 C0 0F 84 34 04 00 00 8B 58 0C 85 DB 0F 84 29 04 00 00",
            ),
        ],
    };

    /// The bytes replaced at every site.
    pub const REPLACED: &'static str = "8B 00 48 83 F8 24";

    /// The new head of the loop that frees the bodies: it goes on while the entry is before the list's end.
    pub const HEAD: &'static str = "8B 43 14 8D 34 A8 3B 73 18 73 2D 8B 36 90";
    /// The bytes between the two pieces, written back as read: they hold addresses that move with the image.
    pub const KEPT: usize = 33;
    /// The new tail of that loop: the next entry, back to the head.
    pub const TAIL: &'static str = "45 EB CE 90 90 90 90 90 90";

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 12;

    /// The routine: the load and decrement of the replaced code; for species 59 it returns with the flags of "equal", for any other with those of the replaced compare.
    pub fn code() -> Vec<u8> {
        h("8B00 48 83F83B 7403 83F824 C3")
    }

    /// Checks every place, then writes the routine, points the sites at it and writes the guards; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let mut free = h(Self::HEAD);
        let kept = image
            .wrapping_add(self.free)
            .wrapping_add(free.len() as u32);
        let Some(kept) = game.read(kept, Self::KEPT) else {
            return Err("the loop that frees the bodies could not be read".into());
        };
        free.extend(kept);
        free.extend(h(Self::TAIL));
        let page = game.allocate(Self::SIZE, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &Self::code()) {
            return Err("the routine could not be written".into());
        }
        // after the routine, each site in one write: call the page, then one filler byte
        for site in self.sites {
            let site = image.wrapping_add(site);
            let mut call = h("E8");
            call.extend(d(page.wrapping_sub(site.wrapping_add(5))));
            call.push(0x90);
            if !game.write(site, &call) {
                return Err("a call to the routine could not be written".into());
            }
        }
        // the loop's two pieces are one write: with only one of them the game crashes whatever the numbers
        if !game.write(image.wrapping_add(self.free), &free) {
            return Err("the guard of the freeing loop could not be written".into());
        }
        for (at, bytes) in self.search {
            if !game.write(image.wrapping_add(at), &h(bytes)) {
                return Err("a guard of the search for a body could not be written".into());
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};

    /// One image below the page and one above it.
    const IMAGES: [u32; 2] = [IMAGE, 134_217_728];

    /// The bytes of the loop between its two pieces, any values.
    const KEPT: [u8; CarcassFeeding::KEPT] = [0xAB; CarcassFeeding::KEPT];

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 4_100_000];
        let known = CarcassFeeding::KNOWN;
        let kept = known.free as usize + h(CarcassFeeding::HEAD).len();
        memory[kept..kept + KEPT.len()].copy_from_slice(&KEPT);
        for (at, expected) in known.checks {
            let e = h(expected);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn every_site_holds_the_replaced_bytes_in_its_check_and_the_routine_replays_them() {
        let replaced = h(CarcassFeeding::REPLACED);
        let known = CarcassFeeding::KNOWN;
        for (site, (at, expected)) in known.sites.iter().zip(known.checks) {
            let from = (site - at) as usize;
            assert_eq!(replaced, h(expected)[from..from + replaced.len()]);
        }
        let code = CarcassFeeding::code();
        assert_eq!(CarcassFeeding::SIZE, code.len());
        assert_eq!(replaced[..3], code[..3]);
        assert_eq!(replaced[3..], code[8..11]);
        let mut decoder =
            iced_x86::Decoder::with_ip(32, &code, PAGE as u64, iced_x86::DecoderOptions::NONE);
        let mut starts = Vec::new();
        while decoder.can_decode() {
            starts.push(decoder.position());
            assert!(!decoder.decode().is_invalid());
        }
        // the jump for 59 lands on the return
        assert_eq!(11, 8 + code[7] as usize);
        assert!(starts.contains(&11));
        assert_eq!(0xC3, code[11]);
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_then_the_calls_then_the_guards() {
        for image in IMAGES {
            let known = CarcassFeeding::KNOWN;
            let mut game = game(image);
            let mut expected = game.memory.clone();
            // the bytes read back: the checks over the loop's start reach into the kept ones
            let kept = known.free as usize + h(CarcassFeeding::HEAD).len();
            let kept = expected[kept..kept + CarcassFeeding::KEPT].to_vec();
            assert_eq!(Ok(()), known.apply(&mut game));
            let places = [
                vec![PAGE],
                known.sites.map(|s| image + s).to_vec(),
                vec![image + known.free],
                known.search.map(|(at, _)| image + at).to_vec(),
            ]
            .concat();
            assert_eq!(places, game.writes.iter().map(|w| w.0).collect::<Vec<_>>());
            assert_eq!(CarcassFeeding::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(CarcassFeeding::code(), game.writes[0].1);
            for (site, (_, call)) in known.sites.iter().zip(&game.writes[1..5]) {
                assert_eq!(6, call.len());
                assert_eq!((0xE8, 0x90), (call[0], call[5]));
                let rel = u32::from_le_bytes(call[1..5].try_into().unwrap());
                assert_eq!(PAGE, (image + site + 5).wrapping_add(rel));
                expected[*site as usize..][..6].copy_from_slice(call);
            }
            let free = [h(CarcassFeeding::HEAD), kept, h(CarcassFeeding::TAIL)].concat();
            assert_eq!(56, free.len());
            assert_eq!(free, game.writes[5].1);
            expected[known.free as usize..][..free.len()].copy_from_slice(&free);
            for (at, bytes) in known.search {
                expected[at as usize..][..h(bytes).len()].copy_from_slice(&h(bytes));
            }
            assert!(expected == game.memory);
        }
    }

    /// The targets of the jumps in `bytes` placed at `at`; every instruction is valid and the bytes end with one.
    fn jumps(at: u32, bytes: &[u8]) -> Vec<u32> {
        let mut decoder =
            iced_x86::Decoder::with_ip(32, bytes, at as u64, iced_x86::DecoderOptions::NONE);
        let mut targets = Vec::new();
        while decoder.can_decode() {
            let instruction = decoder.decode();
            assert!(!instruction.is_invalid());
            if instruction.near_branch_target() != 0 {
                targets.push(instruction.near_branch_target() as u32);
            }
        }
        assert_eq!(bytes.len(), decoder.position());
        targets
    }

    #[test]
    fn each_guard_replaces_bytes_of_the_same_length_and_its_jumps_land_where_the_game_goes_on() {
        let known = CarcassFeeding::KNOWN;
        let head = h(CarcassFeeding::HEAD);
        let tail = h(CarcassFeeding::TAIL);
        let after = known.free + (head.len() + CarcassFeeding::KEPT + tail.len()) as u32;
        assert_eq!(vec![after], jumps(known.free, &head));
        assert_eq!(vec![known.free], jumps(after - tail.len() as u32, &tail));
        let [(first, a), (second, b), (third, c)] = known.search;
        // the empty list leaves the search where the empty count did
        assert_eq!(vec![first + 11 + 0x57], jumps(first, &h(a)));
        assert!(jumps(second, &h(b)).is_empty());
        // no body and no model both arrive at the game's own jump behind the piece
        assert_eq!(vec![third + 21, third + 21], jumps(third, &h(c)));
    }

    #[test]
    fn one_changed_byte_in_any_checked_place_writes_nothing_at_all() {
        let known = CarcassFeeding::KNOWN;
        let clean = game(IMAGE);
        for (n, (at, expected)) in known.checks.iter().enumerate() {
            for byte in 0..h(expected).len() {
                let mut game = clean.clone();
                let i = *at as usize + byte;
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    known.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn another_exe_and_an_unreadable_image_write_nothing() {
        let known = CarcassFeeding::KNOWN;
        for (image, size, why) in [
            (IMAGE, 4_100_000, "check 1 holds other values"),
            (IMAGE, 8192, "check 1 could not be read"),
            (0, 8192, "the game's memory could not be read"),
        ] {
            let mut game = FakeGame::new(image, vec![0; size]);
            assert_eq!(Err(why.to_string()), known.apply(&mut game));
            assert!(game.writes.is_empty());
            assert_eq!(0, game.allocated);
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported() {
        let known = CarcassFeeding::KNOWN;
        for (can_allocate, writes, why) in [
            (false, 0, "no memory could be allocated in the game"),
            (true, 0, "the routine could not be written"),
            (true, 1, "a call to the routine could not be written"),
            (
                true,
                5,
                "the guard of the freeing loop could not be written",
            ),
            (
                true,
                6,
                "a guard of the search for a body could not be written",
            ),
        ] {
            let mut game = game(IMAGE);
            let before = game.memory.clone();
            game.can_allocate = can_allocate;
            game.writes_allowed = writes;
            assert_eq!(Err(why.to_string()), known.apply(&mut game));
            // what was written before the failed write stays: every piece that can be alone is safe alone
            assert_eq!(writes.min(game.writes.len()), game.writes.len());
            assert!(writes > 1 || before == game.memory);
        }
    }
}
