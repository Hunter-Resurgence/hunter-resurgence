use crate::game::{Game, Outcome, d, find, h};

/// The game hands its pages four kinds of calls (a key picked in the options, the error page's message, the lost-connection page's message and the countdown of a player who lost the connection) as text it formats
/// from four templates, and each template calls a function of an object the pages do not define, so nothing happens. The start of each template is replaced by one of the same length that calls the same function
/// on the pages' callback object, and only when that object and the function exist; the rest of each template stays, a space after it keeps the length. Every template and the one place of the game's code that
/// uses each are checked, and the start of the templates must be found exactly four times in the game's read-only data, before anything is written. A write or a read-back that fails is reported and the game starts
/// anyway: a template that was written calls the pages' callback object and one that was not does nothing, as before.
#[derive(Debug, Clone, Copy)]
pub struct KeyBindings {
    /// Offset from the image base of the game's read-only data, where the four templates are.
    pub data: u32,
    /// Its size in bytes.
    pub data_size: u32,
    /// Each template: its offset, the offset of the one instruction that pushes its address (checked, never changed), and the hex of its part after `OLD` (the values it formats).
    pub templates: &'static [(u32, u32, &'static str)],
}

impl KeyBindings {
    pub const KNOWN: Self = Self {
        data: 9805824,
        data_size: 2046265,
        templates: &[
            (10783732, 373748, "25642C2022257322293B"),
            (10783788, 374106, "222573222C2022257322293B"),
            (10783844, 374524, "222573222C2025642C2022257322293B"),
            (10783904, 374910, "25642C2025642C2025752C2022257322293B"),
        ],
    };

    /// The start of every template (43 bytes): the call of a function of the object the pages do not define, when it is a function.
    pub const OLD: &'static str =
        "69662028747970656F662067616D652E2573203D3D3D202766756E6374696F6E27292067616D652E257328";
    /// What replaces it (42 bytes): the same call on the pages' callback object, when that object and the function exist; with the space after the template the length is the same.
    pub const NEW: &'static str =
        "2877696E646F772E657763616C6C6261636B7C7C7B7D292E25732626657763616C6C6261636B2E257328";

    /// Checks every template and its use, then writes the four and reads them back; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        let old = h(Self::OLD);
        for (i, (at, push, tail)) in self.templates.iter().enumerate() {
            let mut before = old.clone();
            before.extend(h(tail));
            before.push(0);
            if game
                .read(image.wrapping_add(*at), before.len())
                .is_none_or(|found| found != before)
            {
                return Err(format!("template {} holds other values", i + 1));
            }
            let mut pushed = vec![104];
            pushed.extend(d(image.wrapping_add(*at)));
            if game
                .read(image.wrapping_add(*push), 5)
                .is_none_or(|used| used != pushed)
            {
                return Err(format!("the use of template {} holds other values", i + 1));
            }
        }
        let Some(data) = game.read(image.wrapping_add(self.data), self.data_size as usize) else {
            return Err("the game's read-only data could not be read".into());
        };
        let starts = find(&data, &old, image.wrapping_add(self.data));
        let mut known: Vec<u32> = self
            .templates
            .iter()
            .map(|t| image.wrapping_add(t.0))
            .collect();
        known.sort_unstable();
        if starts != known {
            return Err(format!(
                "the templates' start is found {} times in the game's data, not at exactly the {} known places",
                starts.len(),
                self.templates.len()
            ));
        }
        let writes: Vec<(u32, Vec<u8>)> = self
            .templates
            .iter()
            .map(|(at, _, tail)| {
                let mut bytes = h(Self::NEW);
                bytes.extend(h(tail));
                bytes.push(32);
                (image.wrapping_add(*at), bytes)
            })
            .collect();
        for (i, (at, bytes)) in writes.iter().enumerate() {
            if !game.write(*at, bytes) {
                return Err(format!(
                    "template {} could not be written ({i} written before it)",
                    i + 1
                ));
            }
        }
        for (i, (at, bytes)) in writes.iter().enumerate() {
            if game
                .read(*at, bytes.len())
                .is_none_or(|back| back != *bytes)
            {
                return Err(format!("template {} reads back otherwise", i + 1));
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};

    const SYNTHETIC: KeyBindings = KeyBindings {
        data: 1000,
        data_size: 500,
        templates: &[
            (1100, 200, KeyBindings::KNOWN.templates[0].2),
            (1200, 210, KeyBindings::KNOWN.templates[1].2),
            (1300, 220, KeyBindings::KNOWN.templates[2].2),
            (1400, 230, KeyBindings::KNOWN.templates[3].2),
        ],
    };

    fn place(memory: &mut [u8], patch: &KeyBindings, image: u32) {
        for (at, push, tail) in patch.templates {
            let mut t = h(KeyBindings::OLD);
            t.extend(h(tail));
            t.push(0);
            memory[*at as usize..*at as usize + t.len()].copy_from_slice(&t);
            let mut p = vec![104];
            p.extend(d(image + at));
            memory[*push as usize..*push as usize + 5].copy_from_slice(&p);
        }
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 4096];
        place(&mut memory, &SYNTHETIC, image);
        FakeGame::new(image, memory)
    }

    #[test]
    fn all_four_templates_call_the_callback_object_and_keep_their_length() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            assert_eq!(Ok(()), SYNTHETIC.apply(&mut g));
            assert_eq!(
                SYNTHETIC
                    .templates
                    .iter()
                    .map(|t| image + t.0)
                    .collect::<Vec<_>>(),
                g.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            for (at, _, tail) in SYNTHETIC.templates {
                let mut expected = h(KeyBindings::NEW);
                expected.extend(h(tail));
                expected.extend([32, 0]);
                assert_eq!(
                    expected,
                    g.at(image + at, h(KeyBindings::OLD).len() + tail.len() / 2 + 1)
                );
            }
            assert_eq!(0, g.allocated);
        }
    }

    #[test]
    fn the_real_templates_have_the_lengths_of_the_game() {
        assert_eq!(43, h(KeyBindings::OLD).len());
        assert_eq!(42, h(KeyBindings::NEW).len());
        assert_eq!(
            vec![53, 55, 59, 61],
            KeyBindings::KNOWN
                .templates
                .iter()
                .map(|t| 43 + t.2.len() / 2)
                .collect::<Vec<_>>()
        );
        let mut memory = vec![0; 12_000_000];
        place(&mut memory, &KeyBindings::KNOWN, IMAGE);
        assert_eq!(
            Ok(()),
            KeyBindings::KNOWN.apply(&mut FakeGame::new(IMAGE, memory))
        );
    }

    #[test]
    fn another_template_or_use_writes_none() {
        for at in [1100, 1252, 1359, 200, 234] {
            let mut g = game(IMAGE);
            g.memory[at] = g.memory[at].wrapping_add(1);
            assert!(SYNTHETIC.apply(&mut g).is_err());
            assert!(g.writes.is_empty());
        }
    }

    #[test]
    fn a_fifth_template_start_in_the_data_writes_none() {
        let old = h(KeyBindings::OLD);
        let mut g = game(IMAGE);
        g.memory[1010..1010 + old.len()].copy_from_slice(&old);
        assert!(SYNTHETIC.apply(&mut g).unwrap_err().contains("5 times"));
        assert!(g.writes.is_empty());
        let mut outside = game(IMAGE);
        outside.memory[2000..2000 + old.len()].copy_from_slice(&old);
        assert_eq!(Ok(()), SYNTHETIC.apply(&mut outside));
    }

    #[test]
    fn a_failed_write_is_reported() {
        for writes in [0, 2] {
            let mut g = game(IMAGE);
            g.writes_allowed = writes;
            assert!(
                SYNTHETIC
                    .apply(&mut g)
                    .unwrap_err()
                    .contains(&format!("template {} could not be written", writes + 1))
            );
        }
    }

    #[test]
    fn a_read_back_that_differs_is_reported() {
        let mut g = game(IMAGE);
        g.lost = Some(1);
        assert_eq!(
            Err("template 2 reads back otherwise".into()),
            SYNTHETIC.apply(&mut g)
        );
    }
}
