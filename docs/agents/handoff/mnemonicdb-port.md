# Port MnemonicDB to Rust

- **Branch:** `claude/project-thread-m15sk3`
- **PR:** #43 (plan + phase 1), #44 (phase 2), merged; phase 3 in a new PR
- **Status item:** none yet; this is a new migration track (see `docs/agents/mnemonicdb-port.md`)
- **Last updated:** 2026-12-07 (phase 3, the cutover)

## Goal

The app's database (MnemonicDB: storage, indexes, transactions, history, change feed, DuckDB queries,
migrations) runs in Rust. C# keeps only thin generated models and wrappers for its callers.

## Decisions

- Owner chose a full port of MnemonicDB to Rust (2026-12-07, confirmed), over keeping it in C#.
- Owner: no Lilypad databases exist yet, so no conversion or on-disk compatibility (confirmed).
- Port the behaviour of upstream `v0.28.2` (what the app uses), not upstream `main` (0.53.x rewrite).
- Storage engine `redb` (pure Rust), confirmed by the owner 2026-12-07, with compaction when the database closes.
- Game hashes database: converted once and hosted on a Lilypad release (owner, 2026-12-07). The owner uploads
  `game_hashes_db.zip` and `manifest.json` to the release `game-hashes-2025-09-30`; builds download it.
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
- Phase 3 (cutover): the app runs on the Rust store. Verified: `cargo test` in `native/`; the whole solution
  builds; these test projects pass on the Rust store: DataModel (44, including undo and collections on converted
  real databases), DataModel.SchemaVersions (21: every migration on 7 converted real databases),
  DataModel.Synchronizer (42), Collections (9), Library (2), GarbageCollection.DataModel (5), CLI (25),
  Games.RedEngine (33), Larian (17), UI (573), Native (49), Backend (62). Not verified: the app on a real
  machine; Stardew `SMAPIGameVersionDiagnosticEmitterTests` fail in the sandbox (SMAPI mapping download).
- Not started: phases 4 to 7.
- Moving code to Rust? Old C# code deleted: yes for storage and transaction processing (RocksDB backend,
  `DatomStore` internals, `NextIdCache`, unique tracking).

## Next steps

1. Owner: run the app on Windows and Linux (install a collection, sync, undo, export/import a setup).
2. Phase 4: the change feed. Then move the as-of/history merges and slice bound checks to Rust (`history.rs`
   exists) and delete the C# enumerators.

## Files and areas touched

`docs/agents/mnemonicdb-port.md`, this note, one paragraph of `docs/agents/rust-migration.md`. Phase 1
touched hot files: `Directory.Packages.props` (7 packages the library needs), `NexusMods.App.sln` (4 projects),
and every `.csproj` that referenced the MnemonicDB packages.

## Traps and open questions

- Upstream `main` is not the version the app uses; clone with `--branch v0.28.2`.
- The 9 upstream migrations were kept (not deleted as first planned): `MigrationService.InitialSetup` records the
  last migration id, so an empty list would break new databases, and the legacy tests exercise the engine.
- `Schema.verified.md` changed once: `UniqueId` is now indexed (the 0.28.2 bootstrap bug fixed in Rust).
- Never convert a RocksDB database with 0.28.2's `ExportAsync`: it drops datoms (see the plan).
