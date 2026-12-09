# Fix the v0.0.4 launch crash on loadouts without a game version

- **Branch:** `lilypad/loadout-game-version-crash`
- **PR:** #85 (ready)
- **Status item:** none yet (feature PR moves its own line when merged)
- **Last updated:** 2026-12-09

## Goal

Launching a game never crashes because a loadout lacks `Loadout/GameVersion`. A setup imported on a machine
whose store version isn't in the frozen file hash database (Cyberpunk 2.5 on Li's machine) used to be written
without the attribute, and `ToolManager.RunTool` read it unguarded on its first log line, so Play threw
`KeyNotFoundException` before anything ran.

## Decisions

- The importer always writes `Loadout/GameVersion`, defaulting to `0.0.0` when the store version is unknown
  (owner confirmed the direction: the crash is the only blocker).
- The synchronizer heals an existing loadout without the attribute on its first sync, so Li's broken loadout
  repairs itself on the first Apply of the fixed build; no database edit needed.
- Every reader of the attribute treats it as optional: `ToolManager` logs "unknown", `loadouts list` renders
  "unknown", `loadout version set` retracts only when present, the undeployable-files diagnostic says "unknown".
- When the version is unknown, the import UI asks the user to name it (owner asked for the prompt). The typed
  version is stored as-is; leaving the field empty imports with the default.
- The version is display-and-warning data only; nothing about file verification depends on it (the Steam/GOG
  file checks use manifest/build ids, not the version).

## State

- Done and verified:
  - `MissingLoadoutGameVersionTests` (3 tests, `tests/NexusMods.DataModel.Synchronizer.Tests`): launch with a
    recording tool doesn't throw; first sync records the default version; `loadouts list`-style rendering shows
    "unknown". All 49 tests of the project pass locally.
  - `LoadoutPortabilityTests.Import_WhenTheStoreVersionIsUnknown_StillRecordsTheGameVersion`: the import writes
    the default version and the "unknown" warning. Verified the test fails when the fix is reverted (old
    behaviour: attribute absent), and passes with it. All 10 portability tests pass.
  - Builds clean: DataModel, Collections, App.UI, Games.FileHashes.
- Done but not verified:
  - The import prompt dialog (UI; no UI test harness here). Checked by build only.
- Not started:
  - STATUS.md line (moves when the PR merges).
- Moving code to Rust? Not applicable (no Rust changes).

## Next steps

1. Wait for CI on PR #85, then merge; move the item into STATUS.md Done and delete this note.

## Files and areas touched

- `src/NexusMods.DataModel/ToolManager.cs` — guarded version reads in the log lines.
- `src/NexusMods.Abstractions.Loadouts.Synchronizers/ALoadoutSynchronizer.cs` — `UpdateLocatorIds` heals a
  loadout without `GameVersion` when the locator ids are unchanged.
- `src/NexusMods.Collections/Portability/LoadoutImporter.cs` — always writes the version (option
  `LoadoutImportOptions.GameVersion` for a user-typed one); the "unknown" warning now compares against the
  default version instead of a missing attribute.
- `src/NexusMods.DataModel/CommandLine/Verbs/LoadoutManagementVerbs.cs` — `loadouts list` and `loadout version set`.
- `src/NexusMods.Games.FileHashes/Emitters/UndeployableLoadoutDueToMissingGameFiles.cs` — diagnostic version.
- `src/NexusMods.Abstractions.Loadouts.Synchronizers/ILoadoutManager.cs` + `src/NexusMods.DataModel/LoadoutManager.cs`
  — `GetKnownGameVersions` for the prompt's "known versions" hint.
- `src/NexusMods.App.UI/Pages/MyLoadouts/GameLoadoutsSectionEntry/GameLoadoutsSectionEntryViewModel.cs` —
  the unknown-version prompt on import; `Language.resx`/`Language.Designer.cs` strings.
- `docs/users/features/SetupFiles.md` — user docs for the unknown-version prompt.

## Traps and open questions

- The file hash database (`src/NexusMods.Games.FileHashes/Resources/`, built 2025-09-30) is frozen; a store
  patch after it (Cyberpunk 2.5, 2026-10-22) is never in it, so "Version: Unknown" is expected on such machines.
  Steam's data holds no version number (only manifest ids, sizes, SHA-1s, creation times), so the label can only
  come from a rebuilt database; that is maintainer work, not app logic.
- `GameRegistry` caches installations; a test that changes a stubbed locator's ids must call
  `GameRegistry.ClearCache()` before re-locating (the portability test does).
- Sandbox test runs need `xdg-settings`/`update-desktop-database` (nix `xdg-utils`, `desktop-file-utils`) for
  the Linux interop dependencies, and the Rust toolchain for `NexusMods.Native` unless
  `-p:LilypadSkipNativeBuild=true`.
