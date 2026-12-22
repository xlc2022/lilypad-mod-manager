# Move the file store and the applying of mods to Rust

- **Branch:** `claude/project-thread-rxisp2` (reused for both PRs)
- **PR:** #126 (file store), then a second one for applying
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

- Done and verified (Rust tests, and the DataModel, GarbageCollection, Synchronizer, Collections and RedEngine tests on
  Linux): the file store, #126. The C# file store and garbage collector code is deleted.
- Not started: applying.

## Next steps

1. `native/lilypad_core/src/apply.rs`: back up, delete, extract and tidy folders in Rust, using `FileStore` directly.
   `ALoadoutSynchronizer.RunActions` keeps the database records, the intrinsic files and the status text.

## Files and areas touched

`native/lilypad_core`, `src/NexusMods.Native`, `src/NexusMods.DataModel`,
`src/NexusMods.Abstractions.Loadouts.Synchronizers`. Hot file: `NexusMods.App.sln`. No schema migration.
