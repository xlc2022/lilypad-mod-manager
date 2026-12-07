# Port MnemonicDB to Rust

- **Branch:** `claude/project-thread-m15sk3`
- **PR:** #43 (merged: plan + phase 1); phase 2 in a new PR
- **Status item:** none yet; this is a new migration track (see `docs/agents/mnemonicdb-port.md`)
- **Last updated:** 2026-12-07 (phase 2 started)

## Goal

The app's database (MnemonicDB: storage, indexes, transactions, history, change feed, DuckDB queries,
migrations) runs in Rust. C# keeps only thin generated models and wrappers for its callers.

## Decisions

- Owner chose a full port of MnemonicDB to Rust (2026-12-07, confirmed), over keeping it in C#.
- Owner: no Lilypad databases exist yet, so no conversion or on-disk compatibility (confirmed).
- Port the behaviour of upstream `v0.28.2` (what the app uses), not upstream `main` (0.53.x rewrite).
- Storage engine `redb` (pure Rust). Benchmark in `mnemonicdb-port.md`; not yet confirmed by the owner.
- Bugs of 0.28.2 are fixed in the port, not copied; each is listed at the top of `native/lilypad_db/src/store.rs`.
- No C# fallbacks; each phase deletes what it replaces.

## State

- Done and verified: the plan (`docs/agents/mnemonicdb-port.md`). Phase 1: upstream `v0.28.2`
  (commit `18a1e81`) of `NexusMods.MnemonicDB`, `.Abstractions`, `.SourceGenerator` and `NexusMods.HyperDuck`
  copied into `src/` unchanged except their `.csproj` files (upstream build conventions kept per project:
  implicit usings off, C# 13; NuGet packaging props and HyperDuck's unused `build/` targets dropped; the stale
  `HyperDuck.csproj` left out). All app references are project references now. Full solution builds; these
  test projects pass: DataModel.SchemaVersions (21), DataModel (44), DataModel.Synchronizer (42), Library (2),
  Collections (9), GarbageCollection.DataModel (5).
- Phase 2 (verified by `cargo test` in `native/`, 21 tests): `native/lilypad_db` with keys, orderings, the `redb`
  store, transaction rules, attribute cache, bootstrap, ids, snapshots, slices, history and as-of views, excise,
  scan update, attribute migration, compaction; benchmark example.
- Not started: phases 3 to 7.
- Moving code to Rust? Old C# code deleted: not yet (no code moved).

## Next steps

1. Phase 3, the cutover. Start with the C ABI of `lilypad_db` in `lilypad_core` (binary, not JSON: see
   "Interop for the database" in the plan): open/close, transact (packed datoms in, tx id and remaps out),
   snapshot handles, slice/history/as-of reads returning packed keys, the tx functions. Then replace
   `src/NexusMods.MnemonicDB/Storage` (`DatomStore`, `RocksDbBackend`) with calls to it, keeping `IDatomStore`,
   `ISnapshot` and the slice descriptors. Snapshots in 0.28.2 iterate keys one by one (`ILowLevelIterator`,
   `ISliceDescriptor.ShouldContinue`); give each slice descriptor its from/to bounds instead of per-key callbacks.
2. Decide with the owner when to compact the `redb` file (on close, or past a freed-space threshold).

## Files and areas touched

`docs/agents/mnemonicdb-port.md`, this note, one paragraph of `docs/agents/rust-migration.md`. Phase 1
touched hot files: `Directory.Packages.props` (7 packages the library needs), `NexusMods.App.sln` (4 projects),
and every `.csproj` that referenced the MnemonicDB packages.

## Traps and open questions

- Upstream `main` is not the version the app uses; clone with `--branch v0.28.2`.
- Phase 3 deletes the 9 upstream migrations and the legacy-database fixtures, since no old databases exist.
  Any branch adding a migration meanwhile should say so here.
