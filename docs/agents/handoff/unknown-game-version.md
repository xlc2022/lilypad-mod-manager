# Recognise game versions the hash database doesn't know

- **Branch:** `claude/project-thread-fhqvlb`
- **PR:** see the open PR from this branch
- **Status item:** none (bug found by the owner on a fresh Steam install, v0.0.1)
- **Last updated:** 2026-12-06

## Goal

A fresh Steam install of a Cyberpunk 2077 patch newer than the file hash database is not reported as
"not a clean install", and no button can delete genuine game files.

## Cause

The app decides which files are vanilla from the upstream hash database
(`github.com/Nexus-Mods/game-hashes`, release `game_hashes_db.zip`). Its last release is 2025-09-30 and it is
not updated any more. For Steam, the loadout's locator IDs are the depot manifest IDs from
`appmanifest_*.acf`; a manifest the database doesn't know contributes no game files, so every file it ships
lands in External Changes, and **Clean folder** (and "stop managing") would delete them.

## Decisions

- No new hash source (Steam depotcache parsing was considered: manifests there may be absent and file names
  are encrypted; not verifiable without a real machine). Instead, ask the user.
- When `IFileHashesService.IsKnownVersion` is false, the Add game flow asks "is this a fresh install?".
  Yes: `ILoadoutManager.RecordCurrentFilesAsGameFiles` stores unknown files of the game folder as
  `LocalGameFile` entities (new model, additive attributes, no migration needed; schema doc updated).
  They join the synchronizer's game-file layer (`Synchronizer.sql`, layer -1 so the hash DB wins).
- On an unknown version the "not a clean install" dialog has no **Clean folder** button.
- `ResetToOriginalGameState` (stop managing) keeps `LocalGameFile`s, and on an unknown version also restores
  everything that was in the folder before it was first managed (initial disk state).
- Unmanaging deletes the `LocalGameFile`s, so the question is asked again on re-manage.

## State

- Done and verified: `UnknownGameVersionTests` (4 tests; two were checked to fail with the fix disabled),
  Synchronizer, DataModel, Collections, SchemaVersions and RedEngine test projects pass locally.
- Done but not verified: the dialogs in the real app; behaviour on the owner's Linux and Windows installs.

## Next steps

1. Owner: remove the game in the app (choose Cancel if the old dialog is open), update, add it again and
   choose "It's a fresh install".
2. Follow-up: a later Steam patch on a managed game still sends changed files to External Changes. Could
   extend `LocalGameFile`s when the locator IDs change (careful: redscript rewrites `r6/cache` at launch).

## Files and areas touched

`ALoadoutSynchronizer.cs`, `LoadoutManager.cs`, `ILoadoutManager.cs`, `IFileHashesService.cs`,
`FileHashesService.cs`, `Synchronizer.sql`, `MyGamesViewModel.cs`, new `LocalGameFile.cs`; hot file
`src/NexusMods.DataModel/Services.cs` (one line). No migration.

## Traps and open questions

- `StubbedFileHasherService` throws for unknown locator IDs; use `UnknownVersionLocatorId` in tests.
- `ReprocessOverrides` alone hides a broken SQL layer in tests; assert on `BuildSyncTree` source types.
