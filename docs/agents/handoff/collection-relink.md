# Re-link imported Nexus collections, and setup import planning in Rust

- **Branch:** `claude/project-thread-gsn3mr`
- **PR:** draft
- **Status item:** Open item 3, "Re-link imported Nexus collections"
- **Last updated:** 2026-12-06

## Goal

A Nexus Mods collection in an imported `.lpd` setup keeps its link to Nexus Mods (update checks work), with the
owner's own changes kept exactly as exported. In the same PR, the import's planning work moves to Rust.

## Decisions

- Owner: the work is done in Rust (2026-12-06). Owner chose "both in this PR" for moving the rest of the import
  planning to Rust. Database writes (MnemonicDB), Nexus downloads and load orders stay C# (see rust-migration.md,
  "Never or last").
- A collection is re-linked completely or not at all. If its revision can't be found or downloaded, it is imported
  as an editable local collection with a warning (the old behaviour). Import is never blocked.
- Format version 3: `PackageCollection.Link` holds the exporting machine's record ids of the collection, revision,
  collection archive and every listed mod with its position. Version 2 files are refused (owner: no compatibility
  needed).

## State

- Done and verified: `native/lilypad_core/src/collection_link.rs` (matching, `cargo test`), exporter writes
  `Link`, importer downloads the revision when missing (needs Nexus sign-in) and remaps ids.
  `LoadoutPortabilityTests.Import_KeepsTheNexusModsLinkOfACollection` and
  `Import_WithoutTheCollectionFile_MakesAnEditableLocalCollection` pass.
- Not verified: a real import on a second machine that has never downloaded the collection (needs the owner).
- In progress: import planning in Rust.

## Files and areas touched

`src/NexusMods.Collections/Portability/*`, `native/lilypad_core/src/{lib,collection_link}.rs`,
`src/NexusMods.Native/{LilypadCore.cs,NativeMethods.g.cs,Collections/}`, `tests/NexusMods.Collections.Tests`.
No schema migration.

## Traps and open questions

- Typed ids (`CollectionMetadataId` etc.) wrap an `EntityId`: use `.Value.Value` for the raw number.
