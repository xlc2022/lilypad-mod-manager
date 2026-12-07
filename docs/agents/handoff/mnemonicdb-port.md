# Port MnemonicDB to Rust

- **Branch:** `claude/project-thread-m15sk3`
- **PR:** draft (plan only so far)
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

- Done and verified: the plan (`docs/agents/mnemonicdb-port.md`).
- Not started: phases 1 to 7.
- Moving code to Rust? Old C# code deleted: not yet (no code moved).

## Next steps

1. Phase 1: vendor the four upstream projects at tag `v0.28.2` (`NexusMods.MnemonicDB`,
   `.Abstractions`, `.SourceGenerator`, `NexusMods.HyperDuck`) into `src/`, switch the NuGet references to
   project references, and confirm the build and tests are unchanged. One PR, no behaviour change.

## Files and areas touched

`docs/agents/mnemonicdb-port.md`, this note, one paragraph of `docs/agents/rust-migration.md`. Phase 1 will
touch hot files: `Directory.Packages.props`, `NexusMods.App.sln`.

## Traps and open questions

- Upstream `main` is not the version the app uses; clone with `--branch v0.28.2`.
- Phase 3 deletes the 9 upstream migrations and the legacy-database fixtures, since no old databases exist.
  Any branch adding a migration meanwhile should say so here.
