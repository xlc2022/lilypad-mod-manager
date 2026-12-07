# Porting MnemonicDB to Rust

The owner decided on 2026-12-07 to port the MnemonicDB database to Rust in full (assessment and options:
the "Decide on MnemonicDB in Rust" project thread). This file is the plan. Each phase is one PR or a short
series, the app ships after every phase, and every phase deletes the C# code it replaces (AGENTS.md, "No C#
fallbacks for Rust code").

## What is being ported

The app uses `NexusMods.MnemonicDB` **0.28.2** (NuGet, 2025-10-13). The upstream repository
(`Nexus-Mods/NexusMods.MnemonicDB`) is archived; its `main` is 0.53.x, a later rewrite the app never used.
Port **0.28.2** (tag `v0.28.2`), not `main`.

| Part (0.28.2) | C# lines | What it does |
| --- | --- | --- |
| `NexusMods.MnemonicDB.Abstractions` | ~9.7k | Datoms, key prefix, value tags and serializers, comparators, attributes, models, transactions, tx functions |
| `NexusMods.MnemonicDB` | ~6.0k | Connection, `DatomStore` and transaction processing, RocksDB backend (RocksDbSharp), snapshots, history, observers, query functions |
| `NexusMods.HyperDuck` | ~5.0k | DuckDB binding: `mdb_*` table functions over the datoms, ambient SQL (`*.sql` files in the app) |
| `NexusMods.MnemonicDB.SourceGenerator` | ~0.6k | Generates typed C# models (`Loadout.ReadOnly`, `Loadout.New`) from model definitions |

In the app: about 310 source files use its types, 75 model definition files (~240 attributes), 42 files use
live observers (mostly screens), 6 SQL files (430 lines) run on HyperDuck, 9 schema migrations in
`src/NexusMods.DataModel.SchemaVersions/Migrations` (since deleted), and undo (`UndoService`) reads history.

## No existing databases: a fresh format

The owner confirmed on 2026-12-07 that no Lilypad databases exist yet anywhere, so there is nothing to convert
and no on-disk compatibility with `MnemonicDB.rocksdb` to keep. The Rust store uses its own file and format
(`<data folder>/Database/lilypad.db`); old RocksDB folders are ignored.

Two kinds of RocksDB databases did exist and were converted once, in phase 3, to MnemonicDB's export format
(`MDBX` version 1, a zip with one `database.mdbx` entry), which the Rust store imports:
- the **game file hashes database** that Nexus Mods published (`Nexus-Mods/game-hashes`, frozen since
  2025-09-30). The owner chose (2026-12-07) to keep the converted file in this repository,
  `src/NexusMods.Games.FileHashes/Resources/` (`game_hashes_db.zip` and `manifest.json`); the build embeds it,
  the app checks the `main` copy of `manifest.json` for a newer one, and imports it into `<hashes folder>/<id>/lilypad.db`;
- the **test fixtures** under `tests/NexusMods.DataModel.Tests/Resources/databases` and
  `tests/NexusMods.DataModel.SchemaVersions.Tests/Resources/Databases`, converted as they were (no migrations
  run), so the legacy-database tests still run every migration on real data, now on the Rust engine.
  Later (2026-12-07, owner's choice) the 9 upstream migrations, the legacy-database tests and their fixtures were
  deleted, and the `DataModel.Tests` snapshots were migrated once and exported again at the current schema, with
  their migration bookkeeping excised. A new database now starts at schema version 0.

The conversion read every index in total order. 0.28.2's own `ExportAsync` used prefix seeks and silently
dropped datoms (for example 146,584 of 3,136,400 in one fixture, 322,646 of 2,231,350 in the hashes
database), so never convert with it.

What the port must keep is the **behaviour** the app relies on, not the bytes: datoms (entity, attribute,
value, transaction, retract), the EAVT/AEVT/AVET/VAET/TxLog orderings, current vs history, as-of reads,
`NoHistory` and unique attributes, partitions and id allocation, and the value types in upstream
`docs/ValueFormat.md`.

**Storage engine: [`redb`](https://github.com/cberner/redb)** (pure Rust, MIT/Apache-2.0, ordered B-tree
tables, single writer with MVCC read transactions). Read transactions map directly onto MnemonicDB snapshots,
and a pure-Rust engine avoids compiling RocksDB's C++ (and libclang) on every build and in CI. Phase 2 confirms
the choice with a benchmark on a large Cyberpunk-sized loadout; if `redb` is too slow, the alternatives are
`fjall` (pure-Rust LSM) or `rocksdb`.

Tests: the upstream 0.28.2 test suite (`tests/NexusMods.MnemonicDB.Tests`, `...Storage.Tests`) describes the
behaviour; its cases are ported to Rust tests or kept as C# tests against the Rust engine.

## End state

- Rust (`native/`, a new `lilypad_db` crate linked into `lilypad_core`) owns storage, indexes, transaction
  processing, history and as-of reads, unique constraints, tx functions, the change feed, the DuckDB query
  layer and schema migrations.
- C# keeps only what C# callers need to talk to it: generated typed models (the source generator stays a C#
  build tool, since its output is C#), a transaction builder, and the observable wrappers the screens bind to.
  These are thin clients of the Rust engine, not a second implementation.
- `RocksDbSharp` and the HyperDuck P/Invoke layer are gone from the app; the database is one `redb` file.
- Moving the app's *writers* (library, loadouts, collections, Nexus metadata) into Rust is not part of this
  plan. It continues engine by engine, as #33 and #41 did, and becomes easier once the database is Rust.

## Interop for the database

The rest of `lilypad_core` passes JSON across the C ABI and makes coarse calls. That is too slow for the
database: screens read thousands of datoms per frame of work. The database gets a **binary ABI**:

- Reads return a Rust-owned buffer of packed datoms (entity, attribute, transaction and tagged value) for a whole index slice,
  plus a handle that C# frees. C# decodes values with the existing value-tag layout. One call per slice, never
  one per datom.
- Snapshots are Rust handles (`db_snapshot_*`); C# `IDb` holds one and frees it when released.
- Transactions cross as one packed buffer of datoms plus temp ids; the result returns the id mapping and the
  new transaction id.
- The change feed: after each commit Rust calls a registered C# function pointer with the new transaction id;
  C# reads the transaction's datoms from the TxLog slice and drives the observers.
- Query results (phase 5) cross as Arrow IPC batches or packed column buffers, decided in that phase.

The general boundary rules in `rust-migration.md` (panics caught, Rust frees what Rust allocates, paths as
bytes) still apply.

## Phases

| # | Phase | Deletes from C# | Effort (agent days) | Needs the owner |
| --- | --- | --- | --- | --- |
| 1 | **Vendor 0.28.2** source (the four projects above) into `src/`, built from source instead of NuGet. No behaviour change. Needed because later phases replace its internals in place. | NuGet references | 1–2 | No |
| 2 | **Rust engine**: `lilypad_db` crate on `redb` with datoms, the five orderings, current/history, transaction processing (retracts, `NoHistory`, unique constraints, id allocation), tx functions (`Excise`, `ScanUpdate`, `FlushAndCompact`, `SimpleMigration`), snapshots and as-of/history reads. Rust tests only; the app does not use it yet. Includes the storage benchmark. | Nothing yet | 8–12 | No |
| 3 | **Cutover**: the app's database opens through Rust (`lilypad.db`). The vendored C# API calls the engine over the binary ABI. The 9 upstream migrations stay (they are the schema baseline and, with the converted fixtures, test the engine on real data). | RocksDB backend, `DatomStore` transaction processing, id cache, RocksDB comparators and prefix extractor, RocksDbSharp | 8–12 | Yes: a real-machine run on Windows and Linux (install, sync, undo, export/import) |
| 4 | **Change feed and observers** from Rust commits; C# observers become thin wrappers. | Observer and event plumbing in `Connection` | 3–5 | Screen check on a real machine |
| 5 | **Query layer**: `mdb_*` DuckDB table functions in Rust (`duckdb` crate, `vtab`), the app's 6 SQL files run there unchanged where possible. | `NexusMods.HyperDuck` | 10–15 | No |
| 6 | **Schema and migrations in Rust**: attribute registration and the migration runner; future migrations are written in Rust. | Migration runner | 3–6 | No |
| 7 | **Clean up**: what is left of the vendored C# is the thin client (models, transaction builder, observers). Rename nothing (`NexusMods.*` stays). | Remaining vendored internals | 3–5 | No |

Total roughly 35–55 agent days. Phases 1 and 2 change nothing for users and can merge quickly. Phase 3 is the
cutover and the highest risk.

## Progress

- Phase 1 (vendored source): done, #43.
- Phase 2 (engine on its own): `native/lilypad_db` has the key layout, the value comparisons and five orderings,
  the store on `redb` (one table, keys in `GlobalCompare` order), transaction processing with the 0.28.2 rules,
  attribute definitions read from datoms, bootstrap, id allocation, snapshots and slices, the history and as-of
  views (`history.rs`), and the transaction functions: `excise`, `scan_update`, `migrate_attributes`
  (`SimpleMigration`) and `compact` (`FlushAndCompact`).
- Differences from 0.28.2, each a bug fix, are listed at the top of `native/lilypad_db/src/store.rs` and
  `history.rs`. In the transaction functions: `excise` and `migrate_attributes` commit in one transaction (0.28.2
  used two or three commits), and turning an attribute's index on or off now fills or clears the history AVET from
  the attribute's history (0.28.2 used its current values for both).

- Phase 3 (cutover): the app's database is the Rust store. `lilypad_core/src/db.rs` is the binary C ABI
  (`lp_db_*`, `lp_snapshot_*`, `lp_cursor_*`), `src/NexusMods.Native/Database/NativeDatabase.cs` its wrapper, and
  `src/NexusMods.MnemonicDB/Storage` (`DatomStore`, `Snapshot`, `NativeIterator`) the client: transactions go
  to Rust as `IndexSegment` bytes; reads drive a Rust cursor (seek, next, previous) one datom at a time, as the
  slice descriptors drove RocksDB iterators. Hashed blobs keep their hash in the key and the rest in the stored
  value, as on RocksDB. The database compacts when it closes (owner's choice, 2026-12-07); `FlushAndCompact`
  changes nothing (every commit is already on disk). Export/import (`MDBX`) is done by Rust. Still C# for now:
  the as-of and history merges (`TimeFiltered*Enumerator`, `HistoryRefDatomEnumerator`) over raw cursors, and the
  slice descriptors' bound checks (`GlobalComparer`); phase 4/7 move or delete them, and `history.rs` is not yet
  used by the app.

- Phases 4 to 7 (one PR, owner's choice):
  - Phase 4: the history and as-of views are Rust cursors (`view.rs`, opened with `lp_cursor_new_view`); the C#
    `AsOfSnapshot`, `HistorySnapshot` and their merging enumerators are deleted. Two 0.28.2 bugs are fixed there:
    a backwards merge took the smaller key, and backwards history pairing crossed values. The change feed is
    Rust (`changes.rs`, `lp_observers_*`): observers register key ranges, each commit's changes (add, update,
    remove) are matched in Rust, and `Connection` only builds the C# change sets. The IntervalTree package is gone.
  - Phase 5: `mdb_Datoms` and one `mdb_<Model>` function per model are registered on DuckDB from Rust
    (`lilypad_core/src/query.rs`, `lp_query_engine_*`), reading snapshots directly. Instead of the `duckdb` crate
    (which would build a second DuckDB from C++), Rust calls the DuckDB C API of the library the app already
    loads, through function pointers C# looks up. The C# `DatomsTableFunction`, `ModelTableFunction` and the
    attribute enum are deleted; HyperDuck keeps running queries, live queries and result mapping in C#
    (`TableRevision` replaces the table functions' revision counters). One deviation: an attribute the database
    doesn't hold yet reads as nulls (or empty lists) instead of failing the query.
  - Phase 6: the schema version and migration log are Rust (`schema.rs`, `lp_db_migration_plan`,
    `lp_db_initial_schema`, `lp_db_transact_migration`). Rust decides which migrations are due and commits each
    transactional migration's changes with its log item and the new version in one transaction (0.28.2 did the
    same in C#; a scanning migration still moves the version right after its in-place rewrite). A database from
    a newer app is now logged as a warning instead of silently skipped. The migrations themselves stay C#: they
    use app services and queries, and there are no new ones yet.
  - Phase 7: dead vendored code deleted (`ListWriter`, `Statement`, the partial datom comparators, the attribute
    enum). Not deleted, because the app still uses them: HyperDuck (queries and result mapping), the C# slice
    descriptors and `GlobalComparer` (bounds of reads), `ActiveConnectionsTable` and `ToStringScalarFn`.

### Storage benchmark (phase 2)

`cargo run --release --example bench` in `native/lilypad_db`, against the same workload run on the vendored C#
library with RocksDB (a throwaway console program, not committed). Workload: one loadout, 2,000 mods installed
one transaction each, 75 files per mod, 7 attributes per file (1,056,000 datoms). Linux cloud sandbox, 2026-12-07.

| Step | C# MnemonicDB + RocksDB | Rust + redb, durable commits | Rust + redb, no sync |
| --- | --- | --- | --- |
| Install 2,000 mods (one transaction each) | 6.0 s (3.0 ms each) | 8.7 s (4.3 ms each) | 4.6 s (2.3 ms each) |
| Read every file of the loadout (152,000 entities) | 1,092 ms | 195 ms | 200 ms |
| 10,000 lookups by hash | 106 ms | 15 ms | 13 ms |
| Disable one mod (76 values replaced) | 7.2 ms | 3.3 ms | 1.4 ms |
| One transaction of 450,000 datoms | 2.4 s | 2.0 s | 1.8 s |
| Size on disk | 84 MB (Zstd) | 481 MB, 185 MB after `compact()` | 558 MB, 185 MB after `compact()` |

RocksDB as MnemonicDB sets it up does not wait for the disk on each commit; durable `redb` commits do, which is
safer and still fast enough. Reads are 5 to 7 times faster. The cost is size: `redb` does not compress, and its
file keeps freed pages until it is compacted. Phase 3 should compact when the app closes (2.5 s for this
database) or when freed space passes a threshold. An LSM engine with compression (`fjall`) would be smaller but
only orders keys bytewise, and case-insensitive string values cannot be encoded so that byte order matches
`GlobalCompare`; that rules it out without a format change.

### Through the app's C# layer (phase 3)

The same workload through `IConnection` (transactions built in C#, reads through slice descriptors), vendored
0.28.2 on RocksDB against this branch, same sandbox:

| Step | RocksDB (0.28.2) | Rust store |
| --- | --- | --- |
| Install 2,000 mods (one transaction each) | 5.7 s (2.8 ms each) | 9.7 s (4.8 ms each) |
| Read every file of the loadout | 961 ms | 378 ms |
| 10,000 lookups by hash | 77 ms | 35 ms |
| Disable one mod (76 values replaced) | 8.6 ms | 16.7 ms |
| One transaction of 450,000 datoms | 2.2 s | 2.6 s |
| Size before closing | 84 MB | 202 MB (about 185 MB after the compaction on close) |

Reads are 2 to 3 times faster. Writes are slower because each commit waits for the disk; RocksDB as 0.28.2 set
it up returned before its log reached the disk. A non-durable redb commit would be faster but is lost if the
app crashes, so commits stay durable.

## Risks

- **Behaviour drift.** The app depends on MnemonicDB's exact semantics (ordering, history, unique checks,
  id allocation). Phase 2 ports the upstream test cases; phase 3 runs the whole app test suite on the Rust
  engine before merging.
- **Build.** The `duckdb` crate's `bundled` feature compiles DuckDB's C++ (phase 5); everything before that is
  pure Rust. Licences (`redb` MIT/Apache-2.0, DuckDB MIT) pass `deny.toml`.
- **Screen performance.** If the binary ABI is not fast enough, screens stall. Phase 3 measures a large
  Cyberpunk loadout (load, sync, undo) against the vendored C# before merging.
- **All games.** Lilypad stays a general mod manager. Every game's test project runs on the
  Rust engine; only Cyberpunk gets a real-machine check.
- **Two branches adding migrations** while phase 6 is open: coordinate through the handoff note.

## Rules for this port

- Port `v0.28.2` behaviour exactly, including its quirks, unless a test shows a bug; then fix it in Rust and
  note it in the PR.
- Parity tests against the vendored C# are encouraged while coding. The merged tests check Rust against
  expected values or fixtures, and the replaced C# is deleted in the same PR.
- Once phase 3 ships, the on-disk format is real user data: any later layout change needs a migration.
