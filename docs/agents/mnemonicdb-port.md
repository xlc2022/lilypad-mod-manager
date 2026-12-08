# The database: MnemonicDB ported to Rust

The app's database was MnemonicDB **0.28.2** (C#, RocksDB). The owner chose on 2026-12-07 to port it to Rust
in full; the port merged in #43, #44, #45 and #48, and RocksDB is gone. This file describes what runs where now,
the decisions behind it, and the traps. It is a reference, not a plan: the port is finished.

## Decisions (owner-confirmed, 2026-12-07)

- Port the behaviour of upstream tag `v0.28.2` (what the app used), not upstream `main` (a 0.53.x rewrite the
  app never used; the upstream repository is archived). 0.28.2 bugs are fixed in Rust, not copied; each is listed
  at the top of `native/lilypad_db/src/store.rs` and `history.rs`.
- Storage engine **`redb`** (pure Rust, ordered B-tree tables, one writer with MVCC read transactions). One
  file, `<data folder>/Database/lilypad.db`. Commits are durable (wait for the disk). The database compacts when
  it closes.
- No conversion from RocksDB: no Lilypad databases existed before the port. Old RocksDB folders are ignored.
- The game hashes database (from Nexus Mods' frozen `game-hashes`) is kept converted in this repository,
  `src/NexusMods.Games.FileHashes/Resources/` (`game_hashes_db.zip`, `manifest.json`). The build embeds it;
  the app checks the `main` copy of `manifest.json` for a newer one and imports it into
  `<hashes folder>/<id>/lilypad.db`.
- No C# fallbacks: each phase deleted the C# it replaced.
- Since #66 (the first build the owner uses for real) the database is real user data. Any later change to the layout or the stored data needs a migration
  (see AGENTS.md, "Database schema changes").

## What runs where

Rust (`native/lilypad_db`, reached through `native/lilypad_core/src/db.rs`, a **binary** C ABI, not JSON):

- Storage, the five orderings (EAVT, AEVT, AVET, VAET, TxLog), transaction processing (retracts, `NoHistory`,
  unique attributes, id allocation), attribute definitions, bootstrap, snapshots and read cursors
  (`lp_db_*`, `lp_snapshot_*`, `lp_cursor_*`).
- Transaction functions: `excise`, `scan_update`, `migrate_attributes` (`SimpleMigration`) and `compact`
  (`FlushAndCompact`, which changes nothing at run time since every commit is already on disk).
- History and as-of views (`view.rs`, opened with `lp_cursor_new_view`).
- The change feed for observers (`changes.rs`, `lp_observers_*`): observers register key ranges, Rust matches
  each commit's adds, updates and removes, and `Connection` only builds the C# change sets.
- The DuckDB table functions `mdb_Datoms` and `mdb_<Model>` (`lilypad_core/src/query.rs`, `lp_query_engine_*`).
  Rust calls the DuckDB C API of the library the app already loads, through function pointers C# looks up
  (`DuckDB.GetNativeExport`), so no second DuckDB is built. An attribute the database doesn't hold yet reads as
  nulls (or empty lists) instead of failing the query.
- The schema version and migration log (`schema.rs`, `lp_db_migration_plan`, `lp_db_initial_schema`,
  `lp_db_transact_migration`): Rust decides which migrations are due and commits each transactional migration
  with its log item and the new version in one transaction. A database from a newer app is logged as a warning.
- Export and import of `MDBX` files (a zip with one `database.mdbx`), used for test databases, the game hashes
  database and the CLI's `datamodel export`.

C# (vendored from 0.28.2 into `src/NexusMods.MnemonicDB*` and `src/NexusMods.HyperDuck`, built from source):

- The source generator for typed models (`Loadout.ReadOnly`, `Loadout.New`), the transaction builder, the
  observable wrappers screens bind to, and `DatomStore`, which only queues transactions and drives Rust cursors.
- The slice descriptors and `GlobalComparer` (the bounds of reads), `ActiveConnectionsTable`, `ToStringScalarFn`.
- HyperDuck: running queries, live queries (`TableRevision`, bumped by `QueryEngine.Revise`) and mapping
  results.
- The migration bodies (they use app services and queries).

Possible follow-ups, none planned: slice bound checks in Rust; HyperDuck's result mapping in Rust. Moving the
app's *writers* (library, loadouts, collections, Nexus metadata) into Rust continues engine by engine, as #33
and #41 did.

## Traps

- Never convert a RocksDB database with 0.28.2's `ExportAsync`: it uses prefix seeks and silently drops datoms
  (146,584 of 3,136,400 in one test fixture). The one-time conversion read every index in total order.
- Upstream `main` is not the version the app uses; clone with `--branch v0.28.2` when comparing.
- csbindgen doesn't export Rust constants: the view modes of `lp_cursor_new_view` (0 history, 1 as-of) are
  written out in `NativeSnapshot.OpenViewCursor`.
- DuckDB keeps the Rust query engine alive until the DuckDB database closes; `QueryEngine.DisposeAsync` frees
  the engine only after that.
- A DuckDB upgrade must keep the C API functions `query.rs` looks up.
- `redb` doesn't compress and keeps freed pages until it compacts, so the file is about twice RocksDB's size.
  An LSM engine with compression (`fjall`) only orders keys bytewise, and case-insensitive string values can't be
  encoded so that byte order matches `GlobalCompare`; that ruled it out.
- Not yet checked on a real machine: install a collection, sync, undo, export/import a setup, and watch that
  screens update live, on Windows and Linux (owner).

## Measurements

### Engine alone (phase 2)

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
safer and still fast enough. Reads are 5 to 7 times faster. The cost is size; compacting this database on
close takes 2.5 s.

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
