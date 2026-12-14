//! The game's memory as the fixes read and write it: the seam a test replaces with a byte array (`crate::fake::FakeGame`).

/// Null when applied, else why not, in the words the launcher logs.
pub type Outcome = Result<(), String>;

pub trait Game {
    /// Where the exe is loaded; 0 when not known.
    fn image(&self) -> u32;
    /// The bytes, or `None` when they cannot all be read. An import slot of the exe reads as it was before the loader filled it in (the place of the import's name), so the checks see what a suspended game holds.
    fn read(&mut self, address: u32, count: usize) -> Option<Vec<u8>>;
    /// Writes over any protection, code included (put back afterwards, the instruction cache flushed); false when it fails.
    fn write(&mut self, address: u32, bytes: &[u8]) -> bool;
    /// A new executable page of at least `size` bytes (also writable when `writable`: a page with data the routine changes); 0 when none.
    fn allocate(&mut self, size: usize, writable: bool) -> u32;
}

/// The 4 little-endian bytes of `value`.
pub fn d(value: u32) -> [u8; 4] {
    value.to_le_bytes()
}

/// The bytes of a hex text; spaces are ignored. The texts are the fixes' own constants, so a bad one is a bug.
pub fn h(hex: &str) -> Vec<u8> {
    let digits: Vec<u8> = hex.bytes().filter(|b| *b != b' ').collect();
    assert!(digits.len().is_multiple_of(2), "odd hex: {hex}");
    digits
        .chunks(2)
        .map(|p| (nibble(p[0]) << 4) | nibble(p[1]))
        .collect()
}

fn nibble(c: u8) -> u8 {
    match c {
        b'0'..=b'9' => c - b'0',
        b'a'..=b'f' => c - b'a' + 10,
        b'A'..=b'F' => c - b'A' + 10,
        _ => panic!("not hex: {}", c as char),
    }
}

/// An expected hex text where `@N` stands for the 4 bytes of `image + N`.
pub fn expect(expected: &str, image: u32) -> Vec<u8> {
    let mut hex = String::with_capacity(expected.len());
    let mut rest = expected;
    while let Some(at) = rest.find('@') {
        hex.push_str(&rest[..at]);
        let tail = &rest[at + 1..];
        let end = tail
            .find(|c: char| !c.is_ascii_digit())
            .unwrap_or(tail.len());
        let n: u32 = tail[..end].parse().expect("@ without a number");
        for b in d(image.wrapping_add(n)) {
            hex.push_str(&format!("{b:02X}"));
        }
        rest = &tail[end..];
    }
    hex.push_str(rest);
    h(&hex)
}

/// Every place of `needle` in `haystack` (overlaps included), as addresses: `at` is the address of the first byte.
pub fn find(haystack: &[u8], needle: &[u8], at: u32) -> Vec<u32> {
    if needle.is_empty() || needle.len() > haystack.len() {
        return Vec::new();
    }
    haystack
        .windows(needle.len())
        .enumerate()
        .filter(|(_, w)| *w == needle)
        .map(|(i, _)| at.wrapping_add(i as u32))
        .collect()
}

/// The `rel32` of a jump or call at `from` (its first byte) of `len` bytes to `to`.
pub fn rel(from: u32, len: u32, to: u32) -> [u8; 4] {
    d(to.wrapping_sub(from.wrapping_add(len)))
}

/// Checks each `(offset, expected)` place against the image (`@N` expanded): `check {i} could not be read` / `check {i} holds other values`, numbered from 1, the words most fixes use.
pub fn check_all(game: &mut impl Game, image: u32, checks: &[(u32, &str)]) -> Outcome {
    for (i, (at, expected)) in checks.iter().enumerate() {
        let expected = expect(expected, image);
        let Some(found) = game.read(image.wrapping_add(*at), expected.len()) else {
            return Err(format!("check {} could not be read", i + 1));
        };
        if found != expected {
            return Err(format!("check {} holds other values", i + 1));
        }
    }
    Ok(())
}
