use crate::game::{Game, Outcome, check_all, h, rel};

/// A species of the content folder that is built on one of the game's own (its model, antlers and scoring are that species') is not that species for the game: six places test for the game's own id and send any other id down the generic path (the
/// antler skeleton of another class whose tines never match, the generic antler colours, another circumference rule, the estimate of another species, no skull price for a male, no migration while unspawned). At each place the compare and its
/// conditional jump are replaced by a jump to a stub in a new page; the stub compares with the game's own id and every kin id and goes where the game would go for its own, or on the original way. One place leaves the compared register to a path
/// that counts on it being the game's own id, so the stub sets it first (the pin). The colour place (`colour`) can be left out: then the kin species have the generic colours.
/// The kin ids are ids the species fixes (`species_slots`) made room for: this applies only after them. Every place is checked before anything is written; the page first, the places last; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct SpeciesKin {
    /// The game's own id, and the ids built on it.
    pub own: u8,
    pub kin: &'static [u8],
    pub sites: &'static [Site],
}

/// One place: the bytes of the compare and its jump (the checked bytes, at least 5), the compare's first bytes without its immediate, where the game goes for its own id and where otherwise (offsets from the image), and the code the
/// own-id way needs before it when it uses the compared register as the id (empty otherwise).
#[derive(Debug, Clone, Copy)]
pub struct Site {
    pub at: u32,
    pub expect: &'static str,
    pub compare: &'static str,
    pub own: u32,
    pub other: u32,
    pub pin: &'static str,
    /// The antler colour place, which the start can leave out.
    pub colour: bool,
}

const fn site(
    at: u32,
    expect: &'static str,
    compare: &'static str,
    own: u32,
    other: u32,
    pin: &'static str,
    colour: bool,
) -> Site {
    Site {
        at,
        expect,
        compare,
        own,
        other,
        pin,
        colour,
    }
}

impl SpeciesKin {
    pub const KNOWN: Self = Self {
        own: 18,
        kin: &[62],
        sites: &[
            // the antler skeleton's class by the species id
            site(
                2306066,
                "83 F8 12 0F 84 89 01 00 00",
                "83 F8",
                2306468,
                2306075,
                "",
                false,
            ),
            // the antler colours
            site(
                2334186,
                "83 FE 12 0F 85 03 02 00 00",
                "83 FE",
                2334195,
                2334710,
                "",
                true,
            ),
            // the circumference rule, whose own-id way counts its loop from the register
            site(
                2336222,
                "83 F8 12 0F 85 E9 00 00 00",
                "83 F8",
                2336231,
                2336464,
                "B8 12 00 00 00",
                false,
            ),
            // the score estimate by the catalogue id
            site(
                2274736,
                "83 FF 12 75 10",
                "83 FF",
                2274741,
                2274757,
                "",
                false,
            ),
            // the confirm page's skull price, a compare with a field of the kill's species
            site(
                1476452,
                "83 7A 5C 12 75 05",
                "83 7A 5C",
                1476458,
                1476463,
                "",
                false,
            ),
            // the migration of an unspawned animal
            site(
                2485925,
                "83 FA 12 75 10",
                "83 FA",
                2485930,
                2485946,
                "",
                false,
            ),
        ],
    };

    /// The places this start writes: all of them, or without the colour one.
    fn chosen(&self, colour: bool) -> Vec<&Site> {
        self.sites.iter().filter(|s| colour || !s.colour).collect()
    }

    /// The stubs, and where each starts in them: per place `compare own; je own-way; (compare kin; je own-way)*; jmp other-way`, the own-way being the pin and a jump to the game's code when there is a pin.
    fn page_bytes(&self, image: u32, page: u32, sites: &[&Site]) -> (Vec<u8>, Vec<usize>) {
        let mut out = Vec::new();
        let mut starts = Vec::new();
        for s in sites {
            let compare = h(s.compare);
            let pin = h(s.pin);
            starts.push(out.len());
            let own_way = if pin.is_empty() {
                image.wrapping_add(s.own)
            } else {
                page.wrapping_add(
                    (out.len() + (compare.len() + 7) * (1 + self.kin.len()) + 5) as u32,
                )
            };
            for id in std::iter::once(&self.own).chain(self.kin) {
                out.extend(&compare);
                out.push(*id);
                out.extend([0x0F, 0x84]);
                let end = page.wrapping_add(out.len() as u32 + 4);
                out.extend(own_way.wrapping_sub(end).to_le_bytes());
            }
            out.push(0xE9);
            let end = page.wrapping_add(out.len() as u32 + 4);
            out.extend(image.wrapping_add(s.other).wrapping_sub(end).to_le_bytes());
            if !pin.is_empty() {
                out.extend(&pin);
                out.push(0xE9);
                let end = page.wrapping_add(out.len() as u32 + 4);
                out.extend(image.wrapping_add(s.own).wrapping_sub(end).to_le_bytes());
            }
        }
        (out, starts)
    }

    /// Checks every place, then writes the page and the places; nothing is written unless every check passed. `colour`: also the antler colour place.
    pub fn apply(&self, game: &mut impl Game, colour: bool) -> Outcome {
        if self.kin.is_empty() || self.kin.iter().any(|k| *k <= self.own || *k >= 0x80) {
            return Err("the species ids are not usable".into());
        }
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        let sites = self.chosen(colour);
        let checks: Vec<(u32, &str)> = sites.iter().map(|s| (s.at, s.expect)).collect();
        check_all(game, image, &checks)?;
        let size = self.page_bytes(image, 0, &sites).0.len();
        let page = game.allocate(size, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        let (stubs, starts) = self.page_bytes(image, page, &sites);
        if !game.write(page, &stubs) {
            return Err("the stubs could not be written".into());
        }
        for (s, start) in sites.iter().zip(starts) {
            let at = image.wrapping_add(s.at);
            let mut jump = vec![0xE9];
            jump.extend(rel(at, 5, page.wrapping_add(start as u32)));
            jump.resize(h(s.expect).len(), 0x90);
            if !game.write(at, &jump) {
                return Err("a place could not be written".into());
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
    use serde::Deserialize;

    const KNOWN: SpeciesKin = SpeciesKin::KNOWN;
    const IMAGE_SIZE: usize = 3_000_000;

    #[derive(Deserialize)]
    struct Write {
        at: u32,
        hex: String,
    }

    #[derive(Deserialize)]
    struct Case {
        image: u32,
        page: u32,
        ids: Vec<u8>,
        tint: bool,
        allocated: usize,
        writes: Vec<Write>,
    }

    #[derive(Deserialize)]
    struct File {
        kin_checks: Vec<(u32, String)>,
        kin: Vec<Case>,
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; IMAGE_SIZE];
        for s in KNOWN.sites {
            let e = expect(s.expect, image);
            memory[s.at as usize..][..e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    #[test]
    fn the_places_and_the_writes_are_the_recorded_ones_at_several_images_pages_and_ids() {
        let file: File = serde_json::from_str(include_str!(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/tests_data/vectors/species.json"
        )))
        .unwrap();
        assert_eq!(
            file.kin_checks,
            KNOWN
                .sites
                .iter()
                .map(|s| (s.at, s.expect.to_string()))
                .collect::<Vec<_>>()
        );
        assert_eq!(4, file.kin.len());
        for case in &file.kin {
            let ids: &'static [u8] = match case.ids.len() {
                1 => KNOWN.kin,
                _ => &[62, 63, 70],
            };
            assert_eq!(case.ids, ids);
            let record = SpeciesKin { kin: ids, ..KNOWN };
            let mut g = game(case.image);
            g.page_at = case.page;
            assert_eq!(Ok(()), record.apply(&mut g, case.tint));
            let written: Vec<(u32, String)> = g.writes.iter().map(|(a, b)| (*a, hex(b))).collect();
            let expected: Vec<(u32, String)> =
                case.writes.iter().map(|w| (w.at, w.hex.clone())).collect();
            assert_eq!(expected, written, "image {} page {}", case.image, case.page);
            assert_eq!(case.allocated, g.allocated);
            assert!(!g.last_writable);
        }
    }

    #[test]
    fn each_place_jumps_to_a_stub_that_takes_the_own_way_for_every_id_and_only_the_places_change() {
        let mut g = game(IMAGE);
        let before = g.memory.clone();
        assert_eq!(Ok(()), KNOWN.apply(&mut g, true));
        assert_eq!(7, g.writes.len());
        assert_eq!(PAGE, g.writes[0].0);
        for (s, (at, bytes)) in KNOWN.sites.iter().zip(g.writes.iter().skip(1)) {
            assert_eq!(IMAGE + s.at, *at);
            let len = h(s.expect).len();
            assert_eq!(len, bytes.len());
            assert_eq!(0xE9, bytes[0]);
            assert!(bytes[5..].iter().all(|b| *b == 0x90));
            // the jump lands in the page, where a compare of the game's own id comes first
            let target = (IMAGE + s.at + 5)
                .wrapping_add(u32::from_le_bytes(bytes[1..5].try_into().unwrap()));
            let stub = &g.page_memory[(target - PAGE) as usize..];
            assert_eq!(&h(s.compare)[..], &stub[..h(s.compare).len()]);
            assert_eq!(18, stub[h(s.compare).len()]);
            // and the kin id's compare follows, with the same jump
            let step = h(s.compare).len() + 7;
            assert_eq!(&h(s.compare)[..], &stub[step..step + h(s.compare).len()]);
            assert_eq!(62, stub[step + h(s.compare).len()]);
            // both compares' jumps land on the same place
            let lands = |at: usize| {
                let end = target + (at + 6) as u32;
                end.wrapping_add(u32::from_le_bytes(stub[at + 2..at + 6].try_into().unwrap()))
            };
            let jcc = h(s.compare).len() + 1;
            assert_eq!(lands(jcc), lands(step + jcc));
        }
        for (i, byte) in before.iter().enumerate() {
            let touched = KNOWN
                .sites
                .iter()
                .any(|s| (s.at as usize..s.at as usize + h(s.expect).len()).contains(&i));
            if !touched {
                assert_eq!(*byte, g.memory[i], "byte {i} changed");
            }
        }
    }

    #[test]
    fn the_pin_sets_the_register_to_the_own_id_before_the_own_way() {
        let mut g = game(IMAGE);
        assert_eq!(Ok(()), KNOWN.apply(&mut g, true));
        let pinned = KNOWN.sites.iter().position(|s| !s.pin.is_empty()).unwrap();
        let (_, jump) = &g.writes[1 + pinned];
        let target = (IMAGE + KNOWN.sites[pinned].at + 5)
            .wrapping_add(u32::from_le_bytes(jump[1..5].try_into().unwrap()));
        let stub = &g.page_memory[(target - PAGE) as usize..];
        // two compares of 2 + 1 bytes + 6 of the jump, the jump to the other way, then the pin and the jump to the own way
        let at = 2 * (3 + 6) + 5;
        assert_eq!(&h("B8 12 00 00 00 E9")[..], &stub[at..at + 6]);
        // the own-way jumps of both compares land on the pin
        for compare in 0..2 {
            let end = target + (compare * 9 + 9) as u32;
            let jcc = &stub[compare * 9 + 5..compare * 9 + 9];
            assert_eq!(
                target + at as u32,
                end.wrapping_add(u32::from_le_bytes(jcc.try_into().unwrap()))
            );
        }
    }

    #[test]
    fn without_the_colour_place_it_is_neither_checked_nor_written() {
        let mut g = game(IMAGE);
        let colour = KNOWN.sites.iter().find(|s| s.colour).unwrap().at;
        g.memory[colour as usize] ^= 1;
        assert_eq!(Ok(()), KNOWN.apply(&mut g, false));
        assert_eq!(6, g.writes.len());
        assert!(g.writes.iter().all(|(a, _)| *a != IMAGE + colour));
        let mut with = game(IMAGE);
        with.memory[colour as usize] ^= 1;
        assert_eq!(
            Err("check 2 holds other values".into()),
            KNOWN.apply(&mut with, true)
        );
    }

    #[test]
    fn any_other_value_in_any_checked_place_writes_nothing_at_all() {
        for image in [IMAGE, 134217728] {
            for (n, s) in KNOWN.sites.iter().enumerate() {
                for i in 0..h(s.expect).len() {
                    let mut g = game(image);
                    g.memory[s.at as usize + i] ^= 1;
                    assert_eq!(
                        Err(format!("check {} holds other values", n + 1)),
                        KNOWN.apply(&mut g, true)
                    );
                    assert!(g.writes.is_empty());
                    assert_eq!(0, g.allocated);
                }
            }
        }
    }

    #[test]
    fn another_exe_an_unreadable_image_and_unusable_ids_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; IMAGE_SIZE]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            KNOWN.apply(&mut other, true)
        );
        let mut short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            KNOWN.apply(&mut short, true)
        );
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unknown, true)
        );
        for kin in [&[][..], &[18], &[128], &[17]] {
            let mut g = game(IMAGE);
            assert_eq!(
                Err("the species ids are not usable".into()),
                SpeciesKin { kin, ..KNOWN }.apply(&mut g, true)
            );
            assert!(g.writes.is_empty());
        }
        for g in [&other, &short, &unknown] {
            assert!(g.writes.is_empty());
            assert_eq!(0, g.allocated);
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_leave_the_places_as_they_were() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".into()),
            KNOWN.apply(&mut no_page, true)
        );
        let mut no_stubs = game(IMAGE);
        no_stubs.writes_allowed = 0;
        assert_eq!(
            Err("the stubs could not be written".into()),
            KNOWN.apply(&mut no_stubs, true)
        );
        let mut no_place = game(IMAGE);
        no_place.writes_allowed = 1;
        assert_eq!(
            Err("a place could not be written".into()),
            KNOWN.apply(&mut no_place, true)
        );
        for g in [&no_page, &no_stubs, &no_place] {
            assert!(g.writes.iter().all(|(a, _)| *a == PAGE));
        }
    }
}
