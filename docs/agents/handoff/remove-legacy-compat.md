# Remove backwards-compatibility code for upstream data

- **Branch:** `claude/project-thread-emtg28`
- **PR:** draft
- **Status item:** none (housekeeping)
- **Last updated:** 2026-12-07

## Goal

Lilypad has no deployments, so nothing has to upgrade old upstream Nexus Mods App databases. Delete the code and
test data that exist only for that.

## Decisions

- Owner: no deployments, so no existing user data, settings, databases or `.lpd` files need support (2026-12-07).
- Remove: the 9 upstream schema migrations, their tests and legacy-database fixtures; record types that only old
  databases contain (`LoadoutGameFilesGroup`, `RedModInfoFile`, `RedModLoadoutGroup`, `SMAPIModLoadoutItem`).
- Keep: the migration runner (Rust schema version and log, `MigrationService`) for Lilypad's own future schema
  changes; Nx .NET/Rust cross-reading (both still write archives); the `.lpd` version check; Nexus v1 API, GOG
  and other external-service compat; MDBX import (fixtures and the game hashes database).
- The `DataModel.Tests` snapshot databases are migrated once and re-exported at the current schema, so they no
  longer need the migrations.

## State

- Not started beyond the inventory.

## Next steps

1. Re-export the `tests/NexusMods.DataModel.Tests/Resources/databases` snapshots after running the current migrations.

## Files and areas touched

`src/NexusMods.DataModel.SchemaVersions`, `tests/NexusMods.DataModel.SchemaVersions.Tests`,
`tests/NexusMods.DataModel.Tests/Resources/databases`, model registrations in `Services.cs` of
`NexusMods.Abstractions.Loadouts`, `NexusMods.Games.RedEngine`, `NexusMods.Games.StardewValley` (hot files).
Schema migration numbering restarts: the next migration is `_0001`.

## Traps and open questions

None yet.
