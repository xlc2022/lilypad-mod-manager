# Loadout engine decisions in Rust

- **Branch:** `claude/project-thread-ky0jyx`
- **PR:** draft
- **Status item:** Housekeeping, stepwise Rust migration (loadout engine decision logic)
- **Last updated:** 2026-12-07

## Goal

The part of the synchronizer that decides what happens to every file when a loadout is applied (match the files
on disk, the previously applied files and the loadout's files by path, then pick the actions from the rule table)
runs in the Rust library. Applying a loadout behaves exactly as before.

## Decisions

- Owner approved (2026-12-07) moving the **decision half** only: the rule table (`Rules/ActionMapping.cs`,
  `SignatureShorthand.cs`, `SignatureBuilder`) and `BuildSyncTree` / `MergeStates` / `ProcessSyncTree` in
  `ALoadoutSynchronizer.cs`. The acting half (`RunActions`: extract, delete, back up, ingest, MnemonicDB writes)
  stays in C# and is **not** approved to move yet.
- MnemonicDB stays in C#. C# reads the records and makes one call to `lp_sync_plan` with three flat lists (disk,
  previous, loadout), each entry with location id, path, hash, and two flags computed in C#: `archived` (file store
  has the hash) and `ignored` (the game's `IsIgnoredBackupPath`). Game hooks therefore cross as data and every game
  keeps working unchanged.
- Rust returns one node per path, in the same order the C# dictionary was built in (loadout, then previous, then
  disk), with indices into the three lists plus the signature and actions. Sizes, entity ids and timestamps never
  cross; C# picks them up from its own lists by index.
- No C# fallback (AGENTS.md rule). The C# rule table is deleted.

## State

- Done and verified:
- Done but not verified:
- Not started: everything
- Moving code to Rust? Old C# code deleted, with no fallback switch or `catch` left: not yet

## Next steps

1. Write `native/lilypad_core/src/sync_plan.rs` with the rule table and the merge.

## Files and areas touched

- `native/lilypad_core/src/sync_plan.rs`, `native/lilypad_core/src/lib.rs`, `src/NexusMods.Native/NativeMethods.g.cs`
- `src/NexusMods.Native/Loadouts/` (new wrapper)
- `src/NexusMods.Abstractions.Loadouts.Synchronizers/` (`ALoadoutSynchronizer.cs`, `ILoadoutSynchronizer.cs`, `Rules/`)
- Callers of `ProcessSyncTree`: `NexusMods.DataModel` (diagnostics, CLI verb), `NexusMods.Games.FileHashes` emitter, tests.

## Traps and open questions

- Path matching must agree with C#'s `GamePath` equality (location id + `RelativePath`).
