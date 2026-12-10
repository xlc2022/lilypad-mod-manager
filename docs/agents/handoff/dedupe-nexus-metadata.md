# List a Nexus Mods mod page once per import

- **Branch:** `lilypad/dedupe-mod-page-metadata`
- **PR:** #91 (ready)
- **Status item:** none; the owner drops the migration, so no STATUS line moves in this PR
- **Last updated:** 2026-12-10

## Goal

A setup import shows the same mod count on every machine: parallel downloads of several files from one Nexus
Mods page resolve that page once, instead of racing into duplicate records that the loadout page and card count.

## Decisions

- The owner (2026-12-10) decided **against** a repair migration for databases that already hold duplicates:
  she will delete the old databases and reinstall the game. The PR keeps only the race fix and its two
  regression tests. Migration number `_0001_` is therefore free again.

## State

- Done and verified:
  - `NexusModsMetadataConcurrencyTests.ConcurrentDownloadsShareOneModPage` fails on the old code
    (`Assert.Single() Failure: The collection contained 2 items`) and passes with the per-UID lookup lock.
  - `ConcurrentRequestsShareOneFileRecord` covers the same race for file records.
  - All non-network `NexusMods.Networking.NexusWebApi.Tests` pass with the fix.
- Done but not verified: nothing local; CI on the PR head.
- Not started: nothing.
- Moving code to Rust? not applicable.

## Next steps

1. Merge when CI is green on the exact head.

## Files and areas touched

`src/NexusMods.Networking.NexusWebApi/NexusModsLibrary.cs`, the concurrency test, CHANGELOG, and this note.

## Traps and open questions

- The lock only serializes the metadata lookup, not the download, so import parallelism is unchanged.
