# Move the file store and the applying of mods to Rust

- **Branch:** `claude/project-thread-rxisp2` (reused for both PRs)
- **PR:** the open draft PR of this branch
- **Status item:** Housekeeping, "Rust migration"
- **Last updated:** 2026-12-22

## Goal

The two parts of the loadout engine that are still C# move to Rust: the rest of the file store (which archive holds
what, reading streams, storing, cleanup of unused files) and the half of the synchronizer that changes the game
folder (back up, delete, extract, tidy folders). The owner approved both on 2026-12-22.

## Decisions

- Two PRs: the file store first, because applying uses it, then applying.
- The database records stay C# (they are MnemonicDB models): C# collects which files are in use and saves what an
  apply did. Extraction of mod downloads stays on 7-Zip.
- The fixes of #122 (missing folders, casing on Linux) and #124 (holding off the cleanup) must keep their tests.

## State

- Not started: everything.
- Old C# code deleted: not yet.

## Next steps

1. `native/lilypad_core/src/file_store.rs` and its wrapper; delete `NexusMods.App.GarbageCollection*`.

## Files and areas touched

`native/lilypad_core`, `src/NexusMods.Native`, `src/NexusMods.DataModel`, `src/NexusMods.App.GarbageCollection*`,
`src/NexusMods.Abstractions.Loadouts.Synchronizers`. Hot file: `NexusMods.App.sln`. No schema migration.
