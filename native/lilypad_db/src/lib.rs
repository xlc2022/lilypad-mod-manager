//! Lilypad's datom database: the port of MnemonicDB 0.28.2 to Rust (see `docs/agents/mnemonicdb-port.md`).
//!
//! Phase 2 of the port: the engine on its own, not yet used by the app.

pub mod attrs;
pub mod compare;
pub mod history;
pub mod key;
pub mod store;
