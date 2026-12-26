use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The "too close" message for a motion predator decoy next to an electronic caller said 400 m while the game refuses only inside the decoy's own distance (10 m): the message's script looks the number up
/// as the electronic caller's, and the game cannot tell the two apart in that lookup. Only the number changes, never which placement is allowed.
/// Three places are pointed at routines in one writable page. The start of the game's distance check keeps, in the page, which item's list of distances that check uses (the held item's). The number lookup of
/// the message, asked for the electronic caller's distance after a check that used the decoys' list, asks for the decoys' distance instead. A number that would be cut to 0 (a distance below half a metre)
/// reads 1. Every place is checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct DecoyMessage {
    /// The distance check's load of its list of distances (7 bytes).
    pub check_site: u32,
    /// The number lookup's loads of the two item ids (8 bytes).
    pub ask_site: u32,
    /// The number lookup's call of the game's float to whole number (5 bytes).
    pub round_site: u32,
    pub to_whole: u32,
    /// The decoys' list of distances.
    pub decoy_list: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// The message's script numbers the items; these are the decoys and the electronic caller.
const DECOY: u8 = 8;
const CALLER: u8 = 12;

impl DecoyMessage {
    pub const KNOWN: Self = Self {
        check_site: 1167477,
        ask_site: 1570609,
        round_site: 1570784,
        to_whole: 8430816,
        decoy_list: 14402512,
        checks: &[
            // the distance check from its start to past the replaced load of the list
            (
                1167424,
                "6A FF 68 @8826959 64 A1 00 00 00 00 50 83 EC 78 A1 @12825424 33 C4 89 44 24 70 53 55 56 57 A1 @12825424 33 C4 50 8D 84 24 8C 00 00 00 64 A3 00 00 00 00 8B 9C 24 A0 00 00 00 33 F6 89 74 24 14 8B F9",
            ),
            // the number lookup: the arguments are read, the two ids loaded (replaced) and the first one looked up
            (
                1570584,
                "89 5C 24 30 89 5C 24 2C FF 15 @9808244 83 C4 10 85 C0 0F 84 EE 00 00 00 8B 44 24 20 8B 74 24 1C 8D 4C 24 14 51 8D 54 24 1C 89 44 24 18 52 B8 @14220096 E8 9F 2D 1F 00",
            ),
            // the end of the number lookup: the item's distance function, half a metre added, the call to replace
            (
                1570769,
                "8B 47 0C 52 FF D0 D8 05 @10755664 83 C4 04 E8 FB AC 68 00 83 7C 24 38 10",
            ),
            // a decoy's own check hands the decoys' list to the distance check
            (4295707, "68 @14402512 55 8D 8E C0 01 00 00 E8 14 44 D0 FF"),
            // a decoy's distance function reads the same list
            (4295152, "83 EC 08 56 8B 74 24 10 56 B8 @14402512"),
            // the float to whole number: cuts the fraction off
            (
                8430816,
                "83 3D @17512012 00 74 2D 55 8B EC 83 EC 08 83 E4 F8 DD 1C 24 F2 0F 2C 04 24 C9 C3",
            ),
            // half a metre
            (10755664, "00 00 00 3F"),
        ],
    };

    /// The page: the list the last distance check used (4 bytes), then the three routines.
    pub const SIZE: usize = 72;
    const CHECK: u32 = 4;
    const ASK: u32 = 22;
    const ROUND: u32 = 57;

    /// The page for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = vec![0; Self::CHECK as usize];
        // keep the list this check uses (replaced load), go on after it
        c.extend(h("8B9C24A0000000 891D"));
        c.extend(d(page));
        c.push(0xE9);
        c.extend(rel(page + Self::CHECK + 13, 5, image + self.check_site + 7));
        // load the asked item's id and the other's (replaced code); the caller's distance asked after a decoy's check: ask for the decoys'
        c.extend(h("8B442420 8B74241C 83F8"));
        c.push(CALLER);
        c.extend(h("7511 813D"));
        c.extend(d(page));
        c.extend(d(image.wrapping_add(self.decoy_list)));
        c.extend(h("7505 B8"));
        c.extend(d(u32::from(DECOY)));
        c.push(0xE9);
        c.extend(rel(page + Self::ASK + 30, 5, image + self.ask_site + 8));
        // the game's float to whole number; 0 (a distance below half a metre) becomes 1
        // (0.45 m for a caller or decoy next to a decoy, 0.25 m for a marker flag next to a caller: the real distance is smaller than what reads)
        c.push(0xE8);
        c.extend(rel(page + Self::ROUND, 5, image + self.to_whole));
        c.extend(h("85C0 7505 B801000000 C3"));
        c
    }

    /// Checks every place, then writes the page and points the three places at it; nothing is written unless every check passed.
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
            return Err("the routine could not be written".into());
        }
        // the record of the check first: alone it changes nothing the player sees
        for (site, opcode, to, length, failed) in [
            (
                self.check_site,
                0xE9,
                Self::CHECK,
                7,
                "the jump from the distance check could not be written",
            ),
            (
                self.ask_site,
                0xE9,
                Self::ASK,
                8,
                "the jump from the number lookup could not be written; only the record of the check is in place, the message is as before",
            ),
            (
                self.round_site,
                0xE8,
                Self::ROUND,
                5,
                "the call for the rounding could not be written; the decoy's number is corrected, a distance below half a metre still reads 0",
            ),
        ] {
            let site = image.wrapping_add(site);
            let mut jump = vec![opcode];
            jump.extend(rel(site, 5, page + to));
            jump.resize(length, 0x90);
            if !game.write(site, &jump) {
                return Err(failed.into());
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

    const KNOWN: DecoyMessage = DecoyMessage::KNOWN;
    const IMAGE_SIZE: usize = 17_600_000;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let bytes = expect(expected, image);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    // the bytes of a jump or call at `from`, worked out here and not with the module's code
    fn to(opcode: &str, from: u32, target: u32) -> Vec<u8> {
        let mut bytes = h(opcode);
        bytes.extend((target.wrapping_sub(from).wrapping_sub(5)).to_le_bytes());
        bytes
    }

    fn page_bytes(image: u32, page: u32) -> Vec<u8> {
        let mut c = vec![0, 0, 0, 0];
        c.extend(h("8B 9C 24 A0 00 00 00 89 1D"));
        c.extend(page.to_le_bytes());
        c.extend(to("E9", page + 17, image + 1167484));
        c.extend(h("8B 44 24 20 8B 74 24 1C 83 F8 0C 75 11 81 3D"));
        c.extend(page.to_le_bytes());
        c.extend((image + 14402512).to_le_bytes());
        c.extend(h("75 05 B8 08 00 00 00"));
        c.extend(to("E9", page + 52, image + 1570617));
        c.extend(to("E8", page + 57, image + 8430816));
        c.extend(h("85 C0 75 05 B8 01 00 00 00 C3"));
        c
    }

    #[test]
    fn the_page_is_the_expected_bytes_at_any_base() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let code = KNOWN.code(image, page);
            assert_eq!(DecoyMessage::SIZE, code.len());
            assert_eq!(page_bytes(image, page), code);
        }
    }

    #[test]
    fn the_routines_decode_to_whole_instructions() {
        let code = KNOWN.code(IMAGE, PAGE);
        for (start, end) in [(4, 22), (22, 57), (57, 72)] {
            let mut decoder = iced_x86::Decoder::with_ip(
                32,
                &code[start..end],
                u64::from(PAGE) + start as u64,
                iced_x86::DecoderOptions::NONE,
            );
            let mut targets = Vec::new();
            while decoder.can_decode() {
                let i = decoder.decode();
                assert_ne!(iced_x86::Code::INVALID, i.code());
                if i.mnemonic() == iced_x86::Mnemonic::Jne {
                    targets.push(i.near_branch32() - PAGE);
                }
            }
            assert_eq!(end - start, decoder.position());
            // both short jumps of the id routine go to its jump back, the one of the rounding routine to its return
            let expected: &[u32] = match start {
                22 => &[52, 52],
                57 => &[71],
                _ => &[],
            };
            assert_eq!(expected, targets);
        }
    }

    #[test]
    fn on_the_expected_bytes_the_three_sites_point_at_the_page() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let mut expected = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            let mut check = to("E9", image + 1167477, PAGE + 4);
            check.extend(h("90 90"));
            let mut ask = to("E9", image + 1570609, PAGE + 22);
            ask.extend(h("90 90 90"));
            let round = to("E8", image + 1570784, PAGE + 57);
            assert_eq!(
                vec![PAGE, image + 1167477, image + 1570609, image + 1570784],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(page_bytes(image, PAGE), game.writes[0].1);
            assert!(game.last_writable);
            // the replaced code is the two loads the page replays and the call it wraps
            for (at, old, new) in [
                (1167477usize, h("8B 9C 24 A0 00 00 00"), check),
                (1570609, h("8B 44 24 20 8B 74 24 1C"), ask),
                (1570784, h("E8 FB AC 68 00"), round),
            ] {
                assert_eq!(old, expected[at..at + old.len()]);
                expected[at..at + new.len()].copy_from_slice(&new);
            }
            assert_eq!(expected, game.memory);
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (at, expected) in KNOWN.checks {
            for i in 0..expect(expected, IMAGE).len() {
                let mut game = game(IMAGE);
                let at = *at as usize + i;
                game.memory[at] = game.memory[at].wrapping_add(1);
                assert!(KNOWN.apply(&mut game).is_err(), "{at}");
                assert!(game.writes.is_empty() && game.allocated == 0);
            }
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".to_string()),
            KNOWN.apply(&mut no_page)
        );
        assert!(no_page.writes.is_empty());
        // (writes that land, the words): the page first, then the three sites
        for (allowed, why) in [
            (0, "the routine could not be written"),
            (1, "the jump from the distance check could not be written"),
            (
                2,
                "the jump from the number lookup could not be written; only the record of the check is in place, the message is as before",
            ),
            (
                3,
                "the call for the rounding could not be written; the decoy's number is corrected, a distance below half a metre still reads 0",
            ),
        ] {
            let mut game = game(IMAGE);
            game.writes_allowed = allowed;
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut game));
            assert_eq!(allowed, game.writes.len());
        }
    }
}
