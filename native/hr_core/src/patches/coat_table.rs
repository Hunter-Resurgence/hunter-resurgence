use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The snowshoe hare's coat tables are filed under a name whose letter case differs from the one its model uses, so the game finds no group and picks one of the three skins at random.
/// Points the two calls of the game's exact name comparison in the coat choice (the group lookup and the layer match) at a small function that calls the game's own `_memicmp`
/// with the same arguments, so letter case is ignored there only; the comparison that groups the tables at load stays exact. Nothing is written unless every check passed.
/// The seasonal event's own tables have the right case, so the fault shows only without the event: about a third of the hares wore its skin and a third were albino. The mule deer has two tables whose names differ only in case, hence the exact grouping.
/// A game started without the launcher keeps the fault; the server judges the ammunition of such a kill by whether the hunt has the event, not by the coat, but a mission's Halloween coat counts it by the coat.
pub struct CoatTable {
    /// Offset from the image base of the call in the table lookup, pointed at the function.
    pub lookup: u32,
    /// The call in the layer match, pointed at the function.
    pub layer: u32,
    /// The exe's import of `_memicmp`.
    pub import: u32,
    /// The places checked before anything is written, in order: the offset and the expected bytes as hex.
    pub checks: &'static [(u32, &'static str)],
}

impl CoatTable {
    pub const KNOWN: Self = Self {
        lookup: 4458892,
        layer: 4470959,
        import: 9806852,
        checks: &[
            // the two calls, with the instructions that show how they are used: the name's address in edx and the length pushed before, the length removed and the result tested against zero after
            (
                4458885,
                "8B 17 EB 02 8B D7 50 E8 BF 06 BC FF 83 C4 04 85 C0",
            ),
            (
                4470950,
                "8B 57 F0 EB 03 8D 57 F0 50 E8 9C D7 BB FF 83 C4 04 85 C0",
            ),
            // the group lookup's first instructions: the game has a second, identical-looking lookup for another kind of group, which is not this one
            (4458816, "53 55 8B 6C 24 0C 56 57 8B 78 20 8B 40 24"),
            // the game's compare: its first instructions, and its two ends (the result in eax, the stack left to the caller)
            (4176, "56 8B 74 24 08 57 83 FE 04 72 19 EB 03"),
            (4275, "C1 F8 1F 5F 83 C8 01 5E C3 5F 33 C0 5E C3"),
            // the import's slot holds the place of its name, which is the hint then the name
            (9806852, "FC D1 B4 00"),
            (11850238, "5F 6D 65 6D 69 63 6D 70 00"),
        ],
    };

    /// The function's size.
    pub const SIZE: usize = 16;

    /// The function for an image loaded at `image`: 16 bytes, written at the start of a page.
    pub fn code(&self, image: u32) -> Vec<u8> {
        [
            // push [esp+4] (the length), push ecx, push edx: the names in the order the game's compare reads them
            &h("FF742404 51 52")[..],
            // call [the import]; add esp, 12; ret (the caller removes the length)
            &h("FF15"),
            &d(image.wrapping_add(self.import)),
            &h("83C40C C3"),
        ]
        .concat()
    }

    fn call(image: u32, at: u32, target: u32) -> Vec<u8> {
        [&h("E8")[..], &rel(image.wrapping_add(at), 5, target)].concat()
    }

    /// Checks every place, then writes the function and points the two calls at it.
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
        if !game.write(page, &self.code(image)) {
            return Err("the compare function could not be written".into());
        }
        // the layer match first: a group found followed by an exact layer match falls back to the random pick, as before, so a failure between the two writes leaves the game as it was
        if game.write(
            image.wrapping_add(self.layer),
            &Self::call(image, self.layer, page),
        ) && game.write(
            image.wrapping_add(self.lookup),
            &Self::call(image, self.lookup, page),
        ) {
            Ok(())
        } else {
            Err("the calls could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::patches::log_lock::tests::decodes;
    use std::sync::LazyLock;

    /// A synthetic exe: the seven places below, beside the other patches' places (all below 3000); the first two end with the call; the rest is zero.
    static COAT_CHECKS: LazyLock<Vec<(u32, &str)>> = LazyLock::new(|| {
        [2993, 3091, 3150, 3200, 3300, 3400, 3500]
            .into_iter()
            .zip(CoatTable::KNOWN.checks)
            .map(|(at, c)| (at, c.1))
            .collect()
    });

    fn coat() -> CoatTable {
        CoatTable {
            lookup: 3000,
            layer: 3100,
            import: 3400,
            checks: &COAT_CHECKS,
        }
    }

    fn place(memory: &mut [u8], checks: &[(u32, &str)]) {
        for (at, expected) in checks {
            let bytes = h(expected);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
    }

    fn game(image: u32) -> FakeGame {
        let mut game = crate::patches::goose_call::tests::game(image);
        place(&mut game.memory, &COAT_CHECKS);
        game
    }

    fn call(image: u32, at: u32) -> Vec<u8> {
        [
            &h("E8")[..],
            &PAGE.wrapping_sub(image + at + 5).to_le_bytes(),
        ]
        .concat()
    }

    fn addresses(game: &FakeGame) -> Vec<u32> {
        game.writes.iter().map(|w| w.0).collect()
    }

    #[test]
    fn the_function_is_the_expected_bytes_at_any_base() {
        // at the image base 4194304 the import's slot is at 14001156; the second base only moves it
        assert_eq!(
            CoatTable::KNOWN.code(4194304),
            h("FF7424045152FF1504A4D50083C40CC3")
        );
        assert_eq!(
            CoatTable::KNOWN.code(13959168),
            h("FF7424045152FF1504A46A0183C40CC3")
        );
        assert_eq!(CoatTable::KNOWN.code(0).len(), CoatTable::SIZE);
        assert_eq!(CoatTable::SIZE, 16);
        let known = CoatTable::KNOWN;
        assert_eq!(known.checks.len(), 7);
        // the two checked calls end where the calls are, and the import is checked
        assert_eq!(known.lookup, known.checks[0].0 + 7);
        assert_eq!(known.layer, known.checks[1].0 + 9);
        assert_eq!(known.import, known.checks[5].0);
    }

    #[test]
    fn the_real_table_runs_through_apply_on_an_image_built_from_its_own_checks() {
        let known = CoatTable::KNOWN;
        // past the last checked place
        let mut memory = vec![0u8; 12_000_000];
        place(&mut memory, known.checks);
        let mut game = FakeGame::new(IMAGE, memory);
        assert_eq!(known.apply(&mut game), Ok(()));
        assert_eq!(
            addresses(&game),
            [PAGE, IMAGE + known.layer, IMAGE + known.lookup]
        );
        assert_eq!(game.writes[0].1, known.code(IMAGE));
    }

    #[test]
    fn on_the_expected_bytes_both_calls_point_at_the_function() {
        // the page above the image, then below it
        for image in [IMAGE, 134217728] {
            let coat = coat();
            let mut game = game(image);
            assert_eq!(coat.apply(&mut game), Ok(()));
            assert_eq!(addresses(&game), [PAGE, image + 3100, image + 3000]);
            assert_eq!(game.writes[0].1, coat.code(image));
            assert_eq!(game.allocated, CoatTable::SIZE);
            assert_eq!(game.at(image + 3000, 5), call(image, 3000));
            assert_eq!(game.at(image + 3100, 5), call(image, 3100));
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        let coat = coat();
        for (i, (at, expected)) in coat.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let at = *at as usize + if last { h(expected).len() - 1 } else { 0 };
                game.memory[at] = game.memory[at].wrapping_add(1);
                assert_eq!(
                    coat.apply(&mut game),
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
            (0..COAT_CHECKS.len())
                .map(|i| {
                    COAT_CHECKS
                        .iter()
                        .enumerate()
                        .map(|(j, c)| if i == j { (8190, "00 00 00 00") } else { *c })
                        .collect()
                })
                .collect()
        });
        for n in 1..=COAT_CHECKS.len() {
            let patch = CoatTable {
                checks: &UNREADABLE[n - 1],
                ..coat()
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
            coat().apply(&mut unknown_image),
            Err("the game's memory could not be read".into())
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn a_second_application_changes_nothing() {
        let coat = coat();
        let mut game = game(IMAGE);
        assert_eq!(coat.apply(&mut game), Ok(()));
        let memory = game.memory.clone();
        assert_eq!(
            coat.apply(&mut game),
            Err("check 1 holds other values".into())
        );
        assert_eq!(game.writes.len(), 3);
        assert_eq!(game.allocated, CoatTable::SIZE);
        assert_eq!(game.memory, memory);
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_calls_keep_their_bytes() {
        let coat = coat();
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_function = game(IMAGE);
        no_function.writes_allowed = 0;
        // the function is written, the first call is not
        let mut no_calls = game(IMAGE);
        no_calls.writes_allowed = 1;
        // the layer match's call is written, the lookup's is not
        let mut no_lookup = game(IMAGE);
        no_lookup.writes_allowed = 2;
        let mut games = [
            (no_page, "no memory could be allocated in the game"),
            (no_function, "the compare function could not be written"),
            (no_calls, "the calls could not be written"),
            (no_lookup, "the calls could not be written"),
        ];
        for (game, why) in &mut games {
            let lookup = game.at(IMAGE + 3000, 5);
            assert_eq!(coat.apply(game), Err((*why).into()));
            assert_eq!(game.allocated, CoatTable::SIZE);
            // the lookup is the last write: until it is made the game finds no table, as before
            assert_eq!(game.at(IMAGE + 3000, 5), lookup);
        }
        assert!(games[0].0.writes.is_empty());
        assert!(games[1].0.writes.is_empty());
        assert_eq!(addresses(&games[2].0), [PAGE]);
        assert_eq!(addresses(&games[3].0), [PAGE, IMAGE + 3100]);
    }

    #[test]
    fn the_function_decodes_as_whole_instructions() {
        for (image, page) in [(4194304, 67108864), (134217728, 2097152)] {
            decodes(&CoatTable::KNOWN.code(image), page);
        }
    }
}
