//! Lilypad's datom database: the port of MnemonicDB 0.28.2 to Rust (see `docs/agents/mnemonicdb-port.md`).
//!
//! The app reaches it through `lilypad_core`'s `lp_db_*` functions.

pub mod attrs;
pub mod changes;
pub mod compare;
pub mod cursor;
pub mod history;
pub mod key;
pub mod schema;
pub mod segment;
pub mod store;
pub mod view;
