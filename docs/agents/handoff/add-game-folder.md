# Add a game from a folder

- **Branch:** `claude/project-thread-3sktli` (agent tooling's name)
- **PR:** draft, "Add a game from a folder"
- **Status item:** new (replaces upstream's obsolete `ManuallyAddedGame` hack)
- **Last updated:** 2026-12-06

## Goal

The owner can point the app at a game folder that no store locator found (My Games page button and CLI). The app
works out which game it is, which store installed it, and treats it like a located game.

## Decisions

- Owner chose (2026-12-06) to build the real feature instead of removing the hack, and to do the folder checks in
  Rust.
- The disk work is in Rust (`native/lilypad_core/src/game_folder.rs`): which game a folder holds, the game's top
  folder when the user picked a folder inside or above it, Windows or Linux build, and store evidence (Steam
  appmanifest with depot manifest ids and Proton prefix; GOG `goggame-*.info`).
- `native/lilypad_core/src/vdf.rs` is the shared text KeyValues parser. The Rust migration thread (step 5, Steam
  detection, `steam.rs`) uses the same one.
- The database record stores only the game id (the app's own `GameId`, not the Nexus one) and the path. Store,
  version ids and the Proton prefix are read from disk on every start, so a Steam patch is picked up.

## State

- Done and verified: Rust module and tests (`cargo test --release`).
- Not started: see the PR description; this note is updated as the work lands.

## Files and areas touched

`native/lilypad_core/src/{game_folder,vdf,lib}.rs`, `src/NexusMods.Native/NativeMethods.g.cs` (generated; the Rust
migration thread also changes it: whoever merges second merges `main` and rebuilds).
