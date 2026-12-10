# Merge duplicate Nexus Mods page and file records

- **Branch:** `lilypad/dedupe-mod-page-metadata`
- **PR:** (draft)
- **Status item:** none yet; a new line in `docs/agents/STATUS.md` Done goes in with this PR
- **Last updated:** 2026-12-10

## Goal

A setup import shows the same number of mods on every machine, and a library that already holds duplicate
Nexus Mods page records (from an older parallel import) is repaired without deleting any installed mod.

## Decisions

- The loadout page and card count one row per Nexus Mods mod page record; the importer downloads mods in
  parallel and `GetOrAddModPage`/`GetOrAddFile` were check-then-create on stale snapshots, so two downloads
  from one page could each add a record. The owner's export (821 files, 789 pages, 17 pages with several
  files) shows the shape; the receiving machine's database decides which pages were double-listed.
- Fix: one lock per UID for the metadata lookup only (256 locks, no unbounded map), so downloads still run
  in parallel but one page/file is resolved once.
- Repair: first migration `_0001_MergeDuplicateNexusModsMetadata` keeps the oldest record per UID, rewrites
  every reference (including loadout items, library items and file metadata), and deletes the duplicates.
  Migration number 1 is claimed here; whoever merges first keeps 1.

## State

- Done and verified:
  - `NexusModsMetadataConcurrencyTests.ConcurrentDownloadsShareOneModPage` failed on the old code with
    `Assert.Single() Failure: The collection contained 2 items` and passes with the lock.
  - `ConcurrentRequestsShareOneFileRecord` covers the same race for files.
  - `DuplicateNexusMetadataMigrationTests.MigrationMergesMetadataWithoutDeletingAnyLibraryItems` (migration
    project), all of `NexusMods.DataModel.SchemaVersions.Tests` (3 tests), and all non-network
    `NexusMods.Networking.NexusWebApi.Tests` (126 tests) pass with the fix.
- Done but not verified: on Li's receiving PC after the migration runs (no real machine here).
- Not started: nothing.
- Moving code to Rust? not applicable.

## Next steps

1. Merge when CI is green on the exact head.

## Files and areas touched

`src/NexusMods.Networking.NexusWebApi/NexusModsLibrary.cs`, `src/NexusMods.DataModel.SchemaVersions/`
(Services.cs + Migrations/), both test projects above, `docs/users/features/SetupFiles.md`. Migration number
`_0001_` is claimed here.

## Traps and open questions

- The migration deletes duplicate records only; `LibraryItem`/`LoadoutFile` records keep their ids, so
  nothing installed or stored is touched. The migration test asserts that explicitly.
