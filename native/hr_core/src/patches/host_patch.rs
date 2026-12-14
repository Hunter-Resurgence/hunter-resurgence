use crate::game::{Game, Outcome, d, find};

/// The direct connection: the game has one host name built in for everything it sends and every page it loads.
/// Writes the name the server announced into a page and points the eight places of the game's code that use the built-in name at it (five register loads,
/// three pushes of the length and the address). Every place is checked first, and the code section must hold the eight patterns exactly there and nowhere else;
/// everything written is read back. A failure is not lenient: a game that would talk to the built-in name cannot play, so the launcher ends it.
pub struct HostPatch {
    /// Offset from the image base of the built-in name.
    pub host: u32,
    /// Offset of the game's code section.
    pub code: u32,
    /// Its size in bytes.
    pub code_size: u32,
    /// The places that load the name's address into a register: the offset of each instruction and its opcode; the 4 bytes after the opcode are the address.
    pub loads: &'static [(u32, u8)],
    /// The places that push the name's length, then its address: the offset of each `push length` (2 bytes), the `push address` follows.
    pub pushes: &'static [u32],
}

/// The longest name: the pushed length is a signed byte.
pub const MAX_LENGTH: usize = 127;

/// A name the game can be pointed at: 1 to 127 characters of `a-z 0-9 . -` with a dot, without `dev` or `beta` (the game takes a host that holds either for a test server).
pub fn valid(name: &str) -> bool {
    (1..=MAX_LENGTH).contains(&name.len())
        && name
            .bytes()
            .all(|c| matches!(c, b'a'..=b'z' | b'0'..=b'9' | b'.' | b'-'))
        && name.contains('.')
        && !name.contains("dev")
        && !name.contains("beta")
}

impl HostPatch {
    pub const KNOWN: Self = Self {
        host: 10767744,
        code: 4096,
        code_size: 9798756,
        loads: &[
            (407668, 186),
            (408981, 184),
            (1402015, 185),
            (1402045, 184),
            (1462746, 184),
        ],
        pushes: &[6066406, 6066420, 6066457],
    };

    /// Checks every place, then writes `name` into a new page, points the eight places at it and reads everything back.
    /// After a failure the game may be patched in part, so the caller must end it. `canonical` is the name the game has built in, which must be at `host`.
    pub fn apply(&self, game: &mut impl Game, canonical: &str, name: &str) -> Outcome {
        if !valid(name) {
            return Err("the announced name is not 1 to 127 characters of a-z 0-9 . - with a dot and without dev or beta".into());
        }
        if canonical.is_empty() || canonical.len() > MAX_LENGTH || !canonical.is_ascii() {
            return Err("game_web_host is not a host name".into());
        }
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        let built = d(image.wrapping_add(self.host));
        let text = [canonical.as_bytes(), &[0]].concat();
        if game
            .read(image.wrapping_add(self.host), text.len())
            .is_none_or(|found| found != text)
        {
            return Err("the game's built-in host name is not game_web_host".into());
        }
        let sites = self.sites(image, canonical.len() as u8, built);
        for (i, (at, bytes)) in sites.iter().enumerate() {
            if game
                .read(*at, bytes.len())
                .is_none_or(|found| found != *bytes)
            {
                return Err(format!("place {} holds other values", i + 1));
            }
        }
        let Some(code) = game.read(image.wrapping_add(self.code), self.code_size as usize) else {
            return Err("the game's code could not be read".into());
        };
        let mut patterns: Vec<&Vec<u8>> = Vec::new();
        for (_, bytes) in &sites {
            if !patterns.contains(&bytes) {
                patterns.push(bytes);
            }
        }
        let mut uses: Vec<u32> = patterns
            .iter()
            .flat_map(|p| find(&code, p, image.wrapping_add(self.code)))
            .collect();
        uses.sort_unstable();
        let mut known: Vec<u32> = sites.iter().map(|s| s.0).collect();
        known.sort_unstable();
        if uses != known {
            return Err(format!(
                "the game's code uses the host name at {} places, not at exactly the {} known ones",
                uses.len(),
                sites.len()
            ));
        }

        let text = [name.as_bytes(), &[0]].concat();
        let page = game.allocate(text.len(), false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        let mut writes = vec![(page, text)];
        writes.extend(self.sites(image, name.len() as u8, d(page)));
        for (i, (at, bytes)) in writes.iter().enumerate() {
            if !game.write(*at, bytes) {
                return Err(if i == 0 {
                    "the name could not be written".into()
                } else {
                    format!("place {i} could not be written")
                });
            }
        }
        for (i, (at, bytes)) in writes.iter().enumerate() {
            if game
                .read(*at, bytes.len())
                .is_none_or(|back| back != *bytes)
            {
                return Err(if i == 0 {
                    "the name reads back otherwise".into()
                } else {
                    format!("place {i} reads back otherwise")
                });
            }
        }
        Ok(())
    }

    /// The eight places with their bytes for a name of `length` at `address`: the loads, then the pushes (`push length; push address`).
    fn sites(&self, image: u32, length: u8, address: [u8; 4]) -> Vec<(u32, Vec<u8>)> {
        let loads = self
            .loads
            .iter()
            .map(|&(at, opcode)| (image.wrapping_add(at), [&[opcode][..], &address].concat()));
        let pushes = self.pushes.iter().map(|&at| {
            (
                image.wrapping_add(at),
                [&[106, length, 104][..], &address].concat(),
            )
        });
        loads.chain(pushes).collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::patches::log_lock::tests::le;

    const CANONICAL: &str = "game.example.test";
    const DIRECT: &str = "play.example.test";

    /// A synthetic exe: the code section from 100 to 500 with five loads and three pushes of the name's address, the name at 600, the rest zero.
    const SYNTHETIC: HostPatch = HostPatch {
        host: 600,
        code: 100,
        code_size: 400,
        loads: &[(120, 186), (140, 184), (160, 185), (180, 184), (200, 184)],
        pushes: &[300, 320, 340],
    };

    fn game_with(patch: &HostPatch, image: u32, size: usize, canonical: &str) -> FakeGame {
        let mut memory = vec![0u8; size];
        let host = patch.host as usize;
        memory[host..host + canonical.len()].copy_from_slice(canonical.as_bytes());
        let address = le(&[image + patch.host]);
        for &(at, opcode) in patch.loads {
            let bytes = [&[opcode][..], &address].concat();
            memory[at as usize..at as usize + 5].copy_from_slice(&bytes);
        }
        for &at in patch.pushes {
            let bytes = [&[106, canonical.len() as u8, 104][..], &address].concat();
            memory[at as usize..at as usize + 7].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    fn game(image: u32) -> FakeGame {
        game_with(&SYNTHETIC, image, 4096, CANONICAL)
    }

    fn assert_refused(game: &FakeGame, outcome: &Outcome) {
        assert!(outcome.is_err());
        assert!(game.writes.is_empty());
        assert_eq!(game.allocated, 0);
    }

    #[test]
    fn the_name_goes_into_a_page_and_the_eight_places_point_at_it() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            assert_eq!(SYNTHETIC.apply(&mut game, CANONICAL, DIRECT), Ok(()));
            assert_eq!(game.allocated, DIRECT.len() + 1);
            assert_eq!(
                game.at(PAGE, DIRECT.len() + 1),
                [DIRECT.as_bytes(), &[0]].concat()
            );
            for &(at, opcode) in SYNTHETIC.loads {
                assert_eq!(
                    game.at(image + at, 5),
                    [&[opcode][..], &le(&[PAGE])].concat()
                );
            }
            for &at in SYNTHETIC.pushes {
                assert_eq!(
                    game.at(image + at, 7),
                    [&[106, DIRECT.len() as u8, 104][..], &le(&[PAGE])].concat()
                );
            }
            assert_eq!(game.writes.len(), 9);
            // the built-in name itself is never changed
            assert_eq!(game.at(image + 600, CANONICAL.len()), CANONICAL.as_bytes());
        }
    }

    #[test]
    fn the_real_patch_runs_through_apply_on_an_image_built_from_its_own_values() {
        let known = HostPatch::KNOWN;
        assert_eq!(known.loads.len(), 5);
        assert_eq!(known.pushes.len(), 3);
        let mut game = game_with(&known, IMAGE, 10_800_000, CANONICAL);
        assert_eq!(known.apply(&mut game, CANONICAL, DIRECT), Ok(()));
        assert_eq!(game.writes.len(), 9);
    }

    #[test]
    fn another_built_in_name_writes_nothing() {
        let mut game = game(IMAGE);
        game.memory[605] = game.memory[605].wrapping_add(1);
        let outcome = SYNTHETIC.apply(&mut game, CANONICAL, DIRECT);
        assert_refused(&game, &outcome);
        // the name must end where game_web_host ends
        let mut longer = game_with(&SYNTHETIC, IMAGE, 4096, &format!("{CANONICAL}x"));
        let outcome = SYNTHETIC.apply(&mut longer, CANONICAL, DIRECT);
        assert_refused(&longer, &outcome);
    }

    #[test]
    fn any_other_byte_at_any_of_the_eight_places_writes_nothing() {
        let places = SYNTHETIC
            .loads
            .iter()
            .map(|l| (l.0, 5))
            .chain(SYNTHETIC.pushes.iter().map(|&p| (p, 7)));
        for (place, (start, len)) in places.enumerate() {
            for at in start..start + len {
                let mut game = game(IMAGE);
                game.memory[at as usize] = game.memory[at as usize].wrapping_add(1);
                let outcome = SYNTHETIC.apply(&mut game, CANONICAL, DIRECT);
                assert_refused(&game, &outcome);
                assert!(
                    outcome
                        .unwrap_err()
                        .contains(&format!("place {} ", place + 1))
                );
            }
        }
    }

    #[test]
    fn a_ninth_use_of_the_name_writes_nothing() {
        // a ninth register load, then a ninth push of the length and the address
        for opcode in [184u8, 186, 106] {
            let mut game = game(IMAGE);
            let address = le(&[IMAGE + 600]);
            let bytes = if opcode == 106 {
                [&[106, CANONICAL.len() as u8, 104][..], &address].concat()
            } else {
                [&[opcode][..], &address].concat()
            };
            game.memory[450..450 + bytes.len()].copy_from_slice(&bytes);
            let outcome = SYNTHETIC.apply(&mut game, CANONICAL, DIRECT);
            assert_refused(&game, &outcome);
        }
    }

    #[test]
    fn the_bare_address_elsewhere_is_no_use() {
        // inside the code section, then at its start: at some load bases other bytes of the game's code read as the address, only the full patterns count
        for at in [450usize, 101] {
            let mut game = game(IMAGE);
            game.memory[at..at + 4].copy_from_slice(&le(&[IMAGE + 600]));
            assert_eq!(SYNTHETIC.apply(&mut game, CANONICAL, DIRECT), Ok(()));
        }
    }

    #[test]
    fn a_use_outside_the_code_section_does_not_count_and_a_missing_one_refuses() {
        let mut outside = game(IMAGE);
        outside.memory[550..554].copy_from_slice(&le(&[IMAGE + 600]));
        assert_eq!(SYNTHETIC.apply(&mut outside, CANONICAL, DIRECT), Ok(()));
        // the last push outside the section: the scan finds seven
        let mut seven = game(IMAGE);
        let outcome = HostPatch {
            code_size: 240,
            ..SYNTHETIC
        }
        .apply(&mut seven, CANONICAL, DIRECT);
        assert_refused(&seven, &outcome);
    }

    #[test]
    fn a_name_that_is_not_a_plain_host_writes_nothing() {
        for name in [
            "",
            "dev.example.test",
            "play.devices.test",
            "beta.example.test",
            "Play.example.test",
            "play example.test",
            "play",
            "play.example.test:443",
        ] {
            let mut game = game(IMAGE);
            let outcome = SYNTHETIC.apply(&mut game, CANONICAL, name);
            assert_refused(&game, &outcome);
            assert!(!valid(name));
        }
    }

    #[test]
    fn the_name_is_at_most_127_characters() {
        let longest = format!("{}.test", "a".repeat(122));
        assert_eq!(longest.len(), 127);
        assert!(valid(&longest));
        assert_eq!(
            SYNTHETIC.apply(&mut game(IMAGE), CANONICAL, &longest),
            Ok(())
        );
        let mut game = game(IMAGE);
        let outcome = SYNTHETIC.apply(&mut game, CANONICAL, &format!("a{longest}"));
        assert_refused(&game, &outcome);
    }

    #[test]
    fn no_page_or_an_unreadable_game_writes_nothing() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        assert!(SYNTHETIC.apply(&mut no_page, CANONICAL, DIRECT).is_err());
        assert!(no_page.writes.is_empty());
        let mut unknown = FakeGame::new(0, vec![0; 4096]);
        let outcome = SYNTHETIC.apply(&mut unknown, CANONICAL, DIRECT);
        assert_refused(&unknown, &outcome);
    }

    #[test]
    fn a_write_that_fails_is_a_failure() {
        // the name, the first place, a middle one, the last place
        for writes in [0, 1, 5, 8] {
            let mut game = game(IMAGE);
            game.writes_allowed = writes;
            assert!(SYNTHETIC.apply(&mut game, CANONICAL, DIRECT).is_err());
            // nothing after the failure
            assert_eq!(game.writes.len(), writes);
        }
    }

    #[test]
    fn a_read_back_that_differs_is_a_failure() {
        for lost in [0, 3, 8] {
            let mut game = game(IMAGE);
            game.lost = Some(lost);
            assert!(
                SYNTHETIC
                    .apply(&mut game, CANONICAL, DIRECT)
                    .unwrap_err()
                    .contains("reads back otherwise")
            );
        }
    }
}
