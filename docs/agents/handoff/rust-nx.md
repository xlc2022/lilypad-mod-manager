# Read the file store with the Rust library (Rust plan step 6, part 1)

- **Branch:** `claude/project-thread-td01uz` (agent tooling's name)
- **PR:** #27
- **Status item:** Housekeeping, Rust migration step 6
- **Last updated:** 2026-12-06

## Goal

The file store's Nx archives (where every mod file is kept) are listed and read by Rust, with every file checked
against its stored hash. Part 2 (separate PR) moves writing archives to Rust.

## Decisions

- Owner (2026-12-06): "Let's tackle 6." Split into reading (this PR) and writing, because reading the archives
  already on the owner's machines is the risky part.
- The reader is written from the published spec and the byte layout of archives made by `NexusMods.Archives.Nx`
  0.6.4 (bit layout notes at the top of `nx.rs`). No third-party Nx crate: `sewer56-archives-nx` is a stale WIP.
- Reading now fails loudly on damaged data (hash mismatch, bad block) with `InvalidDataException`; the .NET
  reader returned the bad bytes. An archive whose table of contents can't be read is logged and skipped at
  startup instead of crashing the whole store.
- Still .NET: `BackupFiles` (writing), `GetFileStream` (random-access stream), GC repacking.
- Fallback to .NET only when the native library can't be loaded, the archive folders aren't on the real file
  system, or `LILYPAD_MANAGED_FILESTORE=1`. Damaged-data errors are not retried with .NET on purpose.
- Also fixed here: the "real disk?" check compared with `FileSystem.Shared`, but the app's file system is a
  different `FileSystem` instance from `AddFileSystem()`. So the Rust folder rescans (PR 21), Steam detection
  (PR 26) and this reader never ran in the real app, only in tests. `RealDisk.Is` replaces the check everywhere,
  with tests that the app's defaults are the Rust paths.

## State

- Done and verified: Rust tests on two fixed archives made by the .NET library (`tests/fixtures/nx`: zstd and
  LZ4, solid, stored and chunked blocks), damaged and foreign files. `NxFileStoreNativeTests` writes archives with
  the app's own `BackupFiles` (53 files: solid, stored, chunked up to 5 MiB) and checks index, extract-to-disk,
  extract-to-memory and `Load` are byte-for-byte the same for both readers; plus a damaged archive. DataModel,
  GC, Synchronizer, Collections and RedEngine test projects pass.
- Not verified: the owner's real archives, and Rust rescans and Steam detection in the real app (they are now
  switched on for the first time) (many GB) and speed on them.

## Next steps

1. Owner: start the app on a machine with an existing setup and apply a loadout.
2. Part 2: writer in Rust (`BackupFiles`), with archives readable by the .NET library (parity both ways).

## Files and areas touched

`native/lilypad_core/{Cargo.toml,src/nx.rs,src/lib.rs,tests/fixtures/nx}`, `src/NexusMods.Native/{Nx/,LilypadCore.cs,NativeMethods.g.cs}`,
`src/NexusMods.DataModel/{NxFileStore.cs,NexusMods.DataModel.csproj}`. No hot files, no schema migration.

## Traps and open questions

- LZ4 blocks can only be decompressed whole, so the reader sizes their buffers from every entry in the block,
  not just the files asked for.
- Blocks start on 4096-byte boundaries after the header pages; entry and block fields are bit-packed
  little-endian with the first-listed field in the high bits.
