use crate::game::{Game, Outcome, check_all, d, h};

/// Only the wolf ate at a carcass: the game's whole scavenging behaviour compares the animal's species with the wolf's at four places (getting hungry at a food area, walking up to the body, getting a rank in the group,
/// and walking to the food area from far away). The wolverine of a content package is a scavenger too.
/// The same six bytes at each place (load the species number, make it an id, compare it with the wolf's) are replaced by a call to one routine in a page of the game's memory, which does the same and also answers "equal"
/// for the wolverine. For every other species the registers and flags stay as they were. The routine holds no address, so it is the same for any base.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// Only carcasses the game placed itself are food for scavengers, not an animal a player killed.
#[derive(Debug, Clone, Copy)]
pub struct CarcassFeeding {
    pub sites: [u32; 4],
    pub checks: &'static [(u32, &'static str)],
}

impl CarcassFeeding {
    pub const KNOWN: Self = Self {
        sites: [3999332, 3881430, 2536288, 2483083],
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
        ],
    };

    /// The bytes replaced at every site.
    pub const REPLACED: &'static str = "8B 00 48 83 F8 24";

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 12;

    /// The routine: the load and decrement of the replaced code; for species 59 it returns with the flags of "equal", for any other with those of the replaced compare.
    pub fn code() -> Vec<u8> {
        h("8B00 48 83F83B 7403 83F824 C3")
    }

    /// Checks every place, then writes the routine and points the sites at it; nothing is written unless every check passed.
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
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};

    /// One image below the page and one above it.
    const IMAGES: [u32; 2] = [IMAGE, 134_217_728];

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 4_100_000];
        for (at, expected) in CarcassFeeding::KNOWN.checks {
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
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_a_call_at_each_site() {
        for image in IMAGES {
            let known = CarcassFeeding::KNOWN;
            let mut game = game(image);
            let mut expected = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            assert_eq!(
                [vec![PAGE], known.sites.map(|s| image + s).to_vec()].concat(),
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(CarcassFeeding::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(CarcassFeeding::code(), game.writes[0].1);
            for (site, (_, call)) in known.sites.iter().zip(&game.writes[1..]) {
                assert_eq!(6, call.len());
                assert_eq!((0xE8, 0x90), (call[0], call[5]));
                let rel = u32::from_le_bytes(call[1..5].try_into().unwrap());
                assert_eq!(PAGE, (image + site + 5).wrapping_add(rel));
                expected[*site as usize..][..6].copy_from_slice(call);
            }
            assert!(expected == game.memory);
        }
    }

    #[test]
    fn one_changed_byte_in_any_checked_place_writes_nothing_at_all() {
        let known = CarcassFeeding::KNOWN;
        for (n, (at, expected)) in known.checks.iter().enumerate() {
            let site = (known.sites[n] - at) as usize;
            for byte in [0, site, site + 5, h(expected).len() - 1] {
                let mut game = game(IMAGE);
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
        ] {
            let mut game = game(IMAGE);
            let before = game.memory.clone();
            game.can_allocate = can_allocate;
            game.writes_allowed = writes;
            assert_eq!(Err(why.to_string()), known.apply(&mut game));
            assert!(before == game.memory);
        }
    }
}
