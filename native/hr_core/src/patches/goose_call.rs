use crate::game::{Game, Outcome, d, h, rel};

/// The Snow Goose's call animation raises an event of its own instead of the one the other birds' calls raise, so its call is heard but never registers as a clue.
/// Points the call that registers each animation event at a small function that hands the game `play_call_sound` in place of exactly `snd_snow_goose_call_sequence`,
/// then jumps to the game's own registration; every other name passes through. Nothing is written unless all five places hold the known values.
pub struct GooseCall {
    /// Offset from the image base of the call that registers one event of an animation, pointed at the function.
    pub site: u32,
    /// The 13 bytes before that call that push its arguments (checked, never changed).
    pub args: u32,
    /// The push of the events' category (checked, never changed).
    pub category_push: u32,
    /// The category's text, `animation_track_event` (checked, never changed).
    pub category: u32,
    /// The game's registration function (its first 12 bytes checked, never changed).
    pub register: u32,
}

impl GooseCall {
    pub const KNOWN: Self = Self {
        site: 5041552,
        args: 5041539,
        category_push: 5041502,
        category: 11006028,
        register: 6946480,
    };

    /// The new name starts this many bytes into the page, after the function; `SIZE` is the whole.
    pub const NAME_AT: u32 = 96;
    pub const SIZE: usize = 124;

    /// The function for an image loaded at `image`, written at `page` (where its new name is).
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        [
            // mov eax, [esp+4] (the name); cmp [eax+16], 28 (its count); jne to the jump; mov eax, [eax] (its characters)
            &h("8B442404 8378101C 7548 8B00")[..],
            // the 28 characters four at a time, each followed by jne to the jump
            &h("8138736E645F 753E 817804736E6F77 7535 8178085F676F6F 752C 81780C73655F63 7523 817810616C6C5F 751A 81781473657175 7511 817818656E6365 7508"),
            // the same name: mov [esp+4], the new name
            &h("C7442404"), &d(page.wrapping_add(Self::NAME_AT)),
            // the jump: mov eax, Register; jmp eax; then filler up to the name
            &h("B8"), &d(image.wrapping_add(self.register)), &h("FFE0 CCCCCCCCCCCCCC"),
            // the new name as the game keeps text: 16 bytes of characters, the count, the capacity, 4 unused bytes
            b"play_call_sound\0", &d(15), &d(15), &d(0),
        ]
        .concat()
    }

    fn call(&self, image: u32, target: u32) -> Vec<u8> {
        [&h("E8")[..], &rel(image.wrapping_add(self.site), 5, target)].concat()
    }

    /// Checks the five places, then writes the function and points the call at it.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        let checks: [(u32, Vec<u8>, &str); 5] = [
            (
                self.site,
                self.call(image, image.wrapping_add(self.register)),
                "the registration call",
            ),
            (
                self.args,
                h("55 8D4C244C 51 56 8BCF 896C247C"),
                "the registration call's arguments",
            ),
            (
                self.category_push,
                [&h("6A15 68")[..], &d(image.wrapping_add(self.category))].concat(),
                "the category's push",
            ),
            (
                self.category,
                b"animation_track_event\0".to_vec(),
                "the category's text",
            ),
            (
                self.register,
                h("55 8BEC 83E4F8 81EC1C040000"),
                "the registration function",
            ),
        ];
        for (at, expected, what) in &checks {
            let Some(found) = game.read(image.wrapping_add(*at), expected.len()) else {
                return Err("the game's memory could not be read".into());
            };
            if found != *expected {
                return Err(format!("other values in {what}"));
            }
        }
        let page = game.allocate(Self::SIZE, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &self.code(image, page)) {
            return Err("the function could not be written".into());
        }
        if game.write(image.wrapping_add(self.site), &self.call(image, page)) {
            Ok(())
        } else {
            Err("the registration call could not be written".into())
        }
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::patches::log_lock::tests::{decodes, le};

    /// A synthetic exe: the five places below, beside the log lock's table at 64; the rest is zero.
    pub(crate) const GOOSE: GooseCall = GooseCall {
        site: 100,
        args: 87,
        category_push: 50,
        category: 200,
        register: 300,
    };

    pub(crate) fn game(image: u32) -> FakeGame {
        let mut game = crate::patches::log_lock::tests::game(image);
        let m = &mut game.memory;
        m[100..105].copy_from_slice(&[&h("E8")[..], &le(&[300 - 105])].concat());
        m[87..100].copy_from_slice(&h("558D4C244C51568BCF896C247C"));
        m[50..57].copy_from_slice(&[&h("6A1568")[..], &le(&[image + 200])].concat());
        m[200..222].copy_from_slice(b"animation_track_event\0");
        m[300..312].copy_from_slice(&h("558BEC83E4F881EC1C040000"));
        game
    }

    fn addresses(game: &FakeGame) -> Vec<u32> {
        game.writes.iter().map(|w| w.0).collect()
    }

    #[test]
    fn on_the_expected_bytes_the_call_points_at_the_function() {
        // the page above the image, then below it
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            assert_eq!(GOOSE.apply(&mut game), Ok(()));
            assert_eq!(addresses(&game), [PAGE, image + 100]);
            assert_eq!(game.writes[0].1, GOOSE.code(image, PAGE));
            assert_eq!(game.allocated, GooseCall::SIZE);
            let call = game.at(image + 100, 5);
            assert_eq!(call[0], 0xE8);
            assert_eq!(
                (image + 105).wrapping_add(u32::from_le_bytes(call[1..5].try_into().unwrap())),
                PAGE
            );
        }
    }

    #[test]
    fn any_other_value_in_the_five_places_writes_nothing() {
        for (at, why) in [
            (101, "other values in the registration call"),
            (99, "other values in the registration call's arguments"),
            (53, "other values in the category's push"),
            (220, "other values in the category's text"),
            (311, "other values in the registration function"),
        ] {
            let mut game = game(IMAGE);
            game.memory[at] = game.memory[at].wrapping_add(1);
            assert_eq!(GOOSE.apply(&mut game), Err(why.into()));
            assert!(game.writes.is_empty());
            assert_eq!(game.allocated, 0);
        }
    }

    #[test]
    fn an_unreadable_game_no_memory_or_a_failed_write_is_reported_and_writes_nothing() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_write = game(IMAGE);
        no_write.writes_allowed = 0;
        let args_outside = GooseCall {
            args: 8190,
            ..GOOSE
        };
        for (patch, mut game, why, allocated) in [
            (
                &GOOSE,
                FakeGame::new(0, vec![0; 8192]),
                "the game's memory could not be read",
                0,
            ),
            (
                &args_outside,
                game(IMAGE),
                "the game's memory could not be read",
                0,
            ),
            (
                &GOOSE,
                no_page,
                "no memory could be allocated in the game",
                GooseCall::SIZE,
            ),
            (
                &GOOSE,
                no_write,
                "the function could not be written",
                GooseCall::SIZE,
            ),
        ] {
            assert_eq!(patch.apply(&mut game), Err(why.into()));
            assert!(game.writes.is_empty());
            assert_eq!(game.allocated, allocated);
        }
    }

    #[test]
    fn a_failed_call_write_is_reported_and_the_call_keeps_its_bytes() {
        let mut game = game(IMAGE);
        game.writes_allowed = 1;
        let call = game.at(IMAGE + 100, 5);
        assert_eq!(
            GOOSE.apply(&mut game),
            Err("the registration call could not be written".into())
        );
        assert_eq!(addresses(&game), [PAGE]);
        assert_eq!(game.writes[0].1, GOOSE.code(IMAGE, PAGE));
        assert_eq!(game.at(IMAGE + 100, 5), call);
    }

    #[test]
    fn the_function_renames_the_goose_call_event_and_jumps_to_the_registration() {
        assert_eq!(
            GooseCall::KNOWN.code(4194304, 67108864),
            h(
                "8B4424048378101C75488B008138736E645F753E817804736E6F7775358178085F676F6F752C81780C73655F637523817810616C6C5F751A817814736571757511817818656E63657508\
               C744240460000004B8B0FEA900FFE0CCCCCCCCCCCCCC706C61795F63616C6C5F736F756E64000F0000000F00000000000000"
            )
        );
        assert_eq!(GooseCall::KNOWN.code(0, 0).len(), GooseCall::SIZE);
    }

    #[test]
    fn the_function_decodes_as_whole_instructions() {
        for (image, page) in [(4194304, 67108864), (134217728, 2097152)] {
            decodes(
                &GooseCall::KNOWN.code(image, page)[..GooseCall::NAME_AT as usize],
                page,
            );
        }
    }
}
