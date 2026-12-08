# Decision records

These are upstream's architecture decision records, kept as history: they explain why the code is shaped the way
it is. They are not updated as Lilypad changes. Records that Lilypad has since superseded carry a warning at the
top:

- [Use xxHash64](backend/0000-use-xxhash64.md): the app uses XXH3 now.
- [Use SQLite](backend/0001-use-sqlite.md): the database is Rust on `redb` (after upstream's RocksDB).
- [Default datastore locations](backend/0013-default-datastore-locations.md) and its
  [meeting notes](meeting-notes/0000-datastore-locations.md): data lives under `LilypadModManager`; no macOS.
- [Use C# and .NET](project/0001-use-csharp-and-dot-net.md): .NET 11, with core logic moving to Rust.
- [Use xUnit](project/0003-use-xunit-testing-framework.md): xUnit v2 and TUnit, on Microsoft.Testing.Platform.

Lilypad's own decisions are recorded in [AGENTS.md](https://github.com/xlc2022/lilypad-mod-manager/blob/main/AGENTS.md) (product decisions and rules) and in
`docs/agents/`.
