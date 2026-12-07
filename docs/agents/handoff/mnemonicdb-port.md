# Port MnemonicDB to Rust

- **Branch:** `claude/project-thread-m15sk3`
- **PR:** #43 (draft: plan + phase 1)
- **Status item:** none yet; this is a new migration track (see `docs/agents/mnemonicdb-port.md`)
- **Last updated:** 2026-12-07

## Goal

The app's database (MnemonicDB: storage, indexes, transactions, history, change feed, DuckDB queries,
migrations) runs in Rust. C# keeps only thin generated models and wrappers for its callers.

## Decisions

- Owner chose a full port of MnemonicDB to Rust (2026-12-07, confirmed), over keeping it in C#.
- Owner: no Lilypad databases exist yet, so no conversion or on-disk compatibility (confirmed).
- Port the behaviour of upstream `v0.28.2` (what the app uses), not upstream `main` (0.53.x rewrite).
- Storage engine `redb` (pure Rust), pending phase 2's benchmark. Not yet confirmed by the owner.
- No C# fallbacks; each phase deletes what it replaces.

## State

- Done and verified: the plan (`docs/agents/mnemonicdb-port.md`). Phase 1: upstream `v0.28.2`
  (commit `18a1e81`) of `NexusMods.MnemonicDB`, `.Abstractions`, `.SourceGenerator` and `NexusMods.HyperDuck`
  copied into `src/` unchanged except their `.csproj` files (upstream build conventions kept per project:
  implicit usings off, C# 13; NuGet packaging props and HyperDuck's unused `build/` targets dropped; the stale
  `HyperDuck.csproj` left out). All app references are project references now. Full solution builds; these
  test projects pass: DataModel.SchemaVersions (21), DataModel (44), DataModel.Synchronizer (42), Library (2),
  Collections (9), GarbageCollection.DataModel (5).
- Not started: phases 2 to 7.
- Moving code to Rust? Old C# code deleted: not yet (no code moved).

## Next steps

1. Phase 2: start the `lilypad_db` crate on `redb` (datoms, orderings, current/history, transactions), with
   tests ported from upstream `tests/NexusMods.MnemonicDB.Tests` at `v0.28.2`, and the storage benchmark.

## Files and areas touched

`docs/agents/mnemonicdb-port.md`, this note, one paragraph of `docs/agents/rust-migration.md`. Phase 1
touched hot files: `Directory.Packages.props` (7 packages the library needs), `NexusMods.App.sln` (4 projects),
and every `.csproj` that referenced the MnemonicDB packages.

## Traps and open questions

- Upstream `main` is not the version the app uses; clone with `--branch v0.28.2`.
- Phase 3 deletes the 9 upstream migrations and the legacy-database fixtures, since no old databases exist.
  Any branch adding a migration meanwhile should say so here.
