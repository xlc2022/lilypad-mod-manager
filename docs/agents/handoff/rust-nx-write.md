# Write the file store with the Rust library (Rust plan step 6, part 2)

- **Branch:** `claude/project-thread-td01uz` (agent tooling's name)
- **PR:** (opened after part 1, PR #27, merged)
- **Status item:** Housekeeping, Rust migration step 6
- **Last updated:** 2026-12-06

## Goal

New Nx archives in the file store (every downloaded or installed mod file goes through `BackupFiles`) are written
by Rust. Part 1 (#27) moved reading.

## Decisions

- Archives keep the exact layout `NexusMods.Archives.Nx` 0.6.4 writes (same header, TOC versions, 1 MiB solid blocks
  and chunks, zstd), so the .NET reader, `GetFileStream` and GC repacking keep working on them unchanged.
- Every input is hashed (xxh3) while it is written. A file whose contents don't match its hash stops the write
  and leaves nothing behind (`InvalidDataException` in C#). The .NET writer only noticed afterwards, as a missing
  entry (`KeyNotFoundException`), which is why `FileStoreTests.Test_ArchiveValidation` now expects the new type.
- Files on the real disk are read in place. Anything else (memory streams, files inside other archives) is first
  copied to `staging-<guid>` next to the archives, removed afterwards.
- The header is written last, into `<archive>.writing`, then renamed, so a crash never leaves a half archive that
  looks valid.
- Same fallback as reading: .NET only when the library can't load, the archive folder isn't on the real disk, or
  `LILYPAD_MANAGED_FILESTORE=1`.

## State

- Done and verified: Rust round-trip tests (every block kind) and hash-mismatch test. `NxFileStoreNativeTests`
  writes the same 53 files with both writers and checks both readers return identical bytes for each, including
  `GetFileStream`. DataModel, GC, Synchronizer, Collections, RedEngine and Native tests pass.
- Not verified: speed and memory on a real collection install (many GB).

## Next steps

1. Owner: install a collection and apply it on a real machine.
2. Possibly later: `GetFileStream` and GC repacking in Rust (not planned).

## Files and areas touched

`native/lilypad_core/src/{nx_write.rs,lib.rs}`, `src/NexusMods.Native/{Nx/NativeNx.cs,LilypadCore.cs,NativeMethods.g.cs}`,
`src/NexusMods.DataModel/NxFileStore.cs`, `tests/NexusMods.DataModel.Tests/{NxFileStoreNativeTests,FileStoreTests}.cs`.

## Traps and open questions

- Blocks are compressed in parallel windows (threads × 2) to bound memory; large chunked files are planned first.
