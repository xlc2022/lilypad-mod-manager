# Rescan game folders with the Rust library (Rust plan step 2)

- **Branch:** `claude/project-thread-td01uz` (agent tooling's name)
- **PR:** "Rescan game folders with the Rust library"
- **Status item:** Housekeeping, Rust migration step 2
- **Last updated:** 2026-12-06

## Goal

The app's game folder rescan (`GameLocationsService.IndexGame`, run on every apply and every "check for changes")
reads the disk through Rust: listing files with sizes and times, and hashing changed files in parallel.

## Decisions

- Only the disk work moved. The decisions stay in C#: which files changed (size and time against the last scan),
  the file hash database shortcut (minimal hash, then the database's full hash), and the path filter.
- The .NET code stays as a fallback: non-real file systems, native errors, or `LILYPAD_MANAGED_INDEXING=1`.
- Wine prefix overlay file systems (GOG/Epic through Wine) map `C:/...` paths, which Rust can't see, so they use
  the .NET code. Steam with Proton uses real paths and goes native.

## State

- Done and verified: Rust unit tests (minimal hash written against its C# definition at every size boundary),
  `NexusMods.Native.Tests` (minimal and full hash equal to the .NET code, times equal to `FileInfo`),
  `NativeIndexingTests` in `NexusMods.DataModel.Synchronizer.Tests` (first scan, rescan with changes, filter: same
  results as the .NET code), DataModel, Synchronizer, Collections and RedEngine test projects all pass.
- Not verified: speed on a real Cyberpunk folder; Windows outside CI.

## Next steps

1. Owner: time "check for changes" on a big modded folder, with and without `LILYPAD_MANAGED_INDEXING=1`.
2. Step 3 (`.lilypad` container) is the next PR.

## Files and areas touched

`native/lilypad_core/src/index.rs`, `lib.rs`, `src/NexusMods.Native/Indexing`, `LilypadCore.cs`,
`src/NexusMods.Backend/Games/GameLocationsService.cs`, `NexusMods.Backend.csproj` (reference + InternalsVisibleTo),
tests above. No schema change, no hot files except `AGENTS.md`.

## Traps and open questions

- `StardewValley.Tests` `Test_TryGetLastSupportedSMAPIVersion` fails in sandboxes without internet (fetches SMAPI
  data); unrelated.
