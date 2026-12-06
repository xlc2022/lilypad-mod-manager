# Read and write setup files with the Rust library (Rust plan step 3)

- **Branch:** `claude/project-thread-td01uz` (agent tooling's name)
- **PR:** #22
- **Status item:** Housekeeping, Rust migration step 3
- **Last updated:** 2026-12-06

## Goal

The `.lpd` setup file container (the zip with the manifest, the fingerprint and the stored files) is read
and written by Rust. Stored files are zstd-compressed and checked against their hashes on export and on import.

## Decisions

- Owner (2026-12-06): setup files use the extension `.lpd` (was `.lilypad`).
- Owner (2026-12-06): no setup files exist yet, so no backwards compatibility. Format version is now 2;
  version 1 files are refused with "made by an early test version ... export it again".
- Only the container moved. Which records and which files go in, and rebuilding the loadout, stay in C#
  (`src/NexusMods.Collections/Portability`). The manifest crosses the boundary as a JSON string.
- No .NET fallback: if the native library doesn't load, export and import fail with its error.
- Export copies the stored files out of the file store into a temporary folder first (Rust can't read the Nx
  store yet, plan step 6), so it needs that much free temporary space. The package appears only when complete
  (`<name>.lpd.tmp`, then renamed).
- Layout: `manifest.json` and `fingerprint.json` (deflate), `blobs/<16 hex digits>` (zstd level 3).

## State

- Done and verified: Rust unit tests in `package.rs` (round trip, hash mismatch on write, damaged and missing
  files on extract, duplicates), `NativePackageTests` in `NexusMods.Native.Tests` (also cancellation),
  `LoadoutPortabilityTests`
  (export then import, import with files restored from the package, fingerprint, wrong file, other versions).
- Not verified: speed and size on a real Cyberpunk setup; Windows outside CI.

## Next steps

1. Owner: export a real setup on one machine and import it on another.

## Files and areas touched

`native/lilypad_core/src/{package.rs,lib.rs}`, `native/lilypad_core/Cargo.toml` (adds the `zip` crate),
`src/NexusMods.Native/{LilypadCore.cs,NativeMethods.g.cs,Packaging/}`,
`src/NexusMods.Collections/Portability/{LoadoutExporter,LoadoutImporter,LoadoutPackage,SetupFingerprintService}.cs`.
No hot files, no schema migration.

## Traps and open questions

- `zip` crate features: only `deflate` and `zstd` are enabled (no AES, no bzip2), which keeps cargo-deny happy.
