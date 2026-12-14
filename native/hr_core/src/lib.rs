//! The launcher's fixes of the game, done in the game's own process, and the host of an optional signed payload (docs/hr-core.md).

pub mod block;
pub mod game;
pub mod patches;

#[cfg(test)]
pub mod fake;
