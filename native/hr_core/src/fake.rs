//! A game made of a byte array, for tests: the image's bytes from `image`, and one page that every allocation returns.

use crate::game::Game;

/// The image base of a test.
pub const IMAGE: u32 = 4_194_304;
/// The address every allocation returns unless a test places the page elsewhere.
pub const PAGE: u32 = 67_108_864;

#[derive(Debug, Clone)]
pub struct FakeGame {
    pub image: u32,
    pub memory: Vec<u8>,
    /// Every write asked for, in order (also the ones that did not land).
    pub writes: Vec<(u32, Vec<u8>)>,
    /// Every read asked for, in order: the address and the count.
    pub reads: Vec<(u32, usize)>,
    pub can_allocate: bool,
    /// How many writes succeed; every later one fails.
    pub writes_allowed: usize,
    /// One write that fails, by its number; the later ones succeed again.
    pub fails_once: Option<usize>,
    /// The sum of the sizes asked for.
    pub allocated: usize,
    /// Whether the last allocation asked for a writable page.
    pub last_writable: bool,
    /// The allocated page's bytes.
    pub page_memory: Vec<u8>,
    pub page_at: u32,
    /// The index of a write that reports success but does not land, so that reading it back differs.
    pub lost: Option<usize>,
    /// The index of a write that fails while later ones land, so that a write after a failure is seen.
    pub refused: Option<usize>,
}

impl FakeGame {
    pub fn new(image: u32, memory: Vec<u8>) -> Self {
        Self {
            image,
            memory,
            writes: Vec::new(),
            reads: Vec::new(),
            can_allocate: true,
            writes_allowed: usize::MAX,
            fails_once: None,
            allocated: 0,
            last_writable: false,
            page_memory: vec![0; 4096],
            page_at: PAGE,
            lost: None,
            refused: None,
        }
    }

    /// The bytes at `address` (image or page), as a read would see them.
    pub fn at(&mut self, address: u32, count: usize) -> Vec<u8> {
        self.read(address, count)
            .expect("outside the fake's memory")
    }

    fn in_page(&self, address: u32, count: usize) -> Option<usize> {
        let off = address.checked_sub(self.page_at)? as usize;
        (off + count <= self.page_memory.len()).then_some(off)
    }

    fn in_image(&self, address: u32, count: usize) -> Option<usize> {
        if self.image == 0 {
            return None;
        }
        let off = address.checked_sub(self.image)? as usize;
        (off + count <= self.memory.len()).then_some(off)
    }
}

impl Game for FakeGame {
    fn image(&self) -> u32 {
        self.image
    }

    fn read(&mut self, address: u32, count: usize) -> Option<Vec<u8>> {
        self.reads.push((address, count));
        if let Some(off) = self.in_page(address, count) {
            return Some(self.page_memory[off..off + count].to_vec());
        }
        let off = self.in_image(address, count)?;
        Some(self.memory[off..off + count].to_vec())
    }

    fn write(&mut self, address: u32, bytes: &[u8]) -> bool {
        if self.writes.len() >= self.writes_allowed {
            return false;
        }
        if self.fails_once == Some(self.writes.len()) {
            self.fails_once = None;
            return false;
        }
        self.writes.push((address, bytes.to_vec()));
        if Some(self.writes.len() - 1) == self.refused {
            return false;
        }
        if Some(self.writes.len() - 1) == self.lost {
            return true;
        }
        if let Some(off) = self.in_page(address, bytes.len()) {
            self.page_memory[off..off + bytes.len()].copy_from_slice(bytes);
        } else if let Some(off) = self.in_image(address, bytes.len()) {
            self.memory[off..off + bytes.len()].copy_from_slice(bytes);
        }
        true
    }

    fn allocate(&mut self, size: usize, writable: bool) -> u32 {
        self.allocated += size;
        self.last_writable = writable;
        if self.can_allocate { self.page_at } else { 0 }
    }
}
