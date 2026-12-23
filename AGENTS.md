# AGENTS.md

Read this file first if you are a coding agent (or a person) picking up work on Lilypad Mod Manager.
It says what the project is, how to build and test it, the rules every change follows, and how several
agents can work at the same time without stepping on each other.

Related files:

- [`docs/agents/STATUS.md`](docs/agents/STATUS.md): what is done, what is open, and what to pick up next.
- [`docs/agents/handoff/`](docs/agents/handoff/README.md): one handoff note per piece of work in progress.
- `CLAUDE.md` only points back here. Keep all agent guidance in this file.

## What this project is

Lilypad Mod Manager is a fork of the open-source Nexus Mods app (upstream: `Nexus-Mods/NexusMods.App`,
discontinued in January 2026). It is C# / .NET 11 with an Avalonia UI, and targets **Windows and Linux** only.

The goal: run large **Cyberpunk 2077** modpacks (Steam copy, Proton on Linux) and play the **same save** on many
Windows and Linux machines. The owner downloads curated Nexus Mods collections with a Premium account, customizes
them, and moves a whole setup between machines as **one exported file**. Files are never synced between machines
any other way.

Product decisions already made (do not reopen them without the owner):

- The name is Lilypad Mod Manager. No Nexus Mods or NMM branding in user-facing text or READMEs; one credit
  line in the README stays.
- No telemetry of any kind.
- Cross-machine checks **warn and never block** a launch or an import.
- macOS is not a target.
- Lilypad stays a **general Nexus Mods mod manager**: keep every game upstream supports, not just Cyberpunk 2077.
  Don't propose cutting game support.
- New logic goes in **Rust** (`native/`) wherever practical, not C#. The UI, the Nexus Mods API client and game
  support stay C# (see [`docs/agents/rust-migration.md`](docs/agents/rust-migration.md)).
- Archives are extracted by the bundled 7-Zip (`7zz`); extraction is not being rewritten in Rust.
- Code namespaces and project names stay `NexusMods.*`. Renaming them would make every upstream fix
  impossible to port and is not planned. What users see is Lilypad: the program file is `LilypadModManager`
  (`AssemblyName` of `src/NexusMods.App`), the logs are `lilypad.*.log`, and the packages are
  `LilypadModManager-<version>-...`.

## Repository layout

| Path | What is there |
| --- | --- |
| `src/NexusMods.App` | The executable, built as `LilypadModManager` (`.exe` on Windows): entry point, DI wiring, packaging metadata. |
| `src/NexusMods.App.UI` | Avalonia views and view models. |
| `src/NexusMods.DataModel`, `src/NexusMods.Abstractions.Loadouts*` | Loadout database (MnemonicDB, datoms) and the synchronizer that builds the game folder. |
| `src/NexusMods.Games.RedEngine` | Cyberpunk 2077 support (installers, REDmod, load order, diagnostics). |
| `src/NexusMods.Collections` | Nexus collections install. `Portability/` holds the Lilypad one-file export/import (`.lpd`). |
| `src/NexusMods.Networking.NexusWebApi` | Nexus Mods API, login, downloads. `games.json` is the committed games list. |
| `src/NexusMods.Cli`, `src/NexusMods.App.Cli` | CLI verbs (the app binary doubles as the CLI). |
| `tests/` | Test projects, mostly xUnit v2. `NexusMods.Backend.Tests` and `NexusMods.Sdk.Tests` use TUnit. All run on Microsoft.Testing.Platform (see Toolchain). |
| `tests/Games/NexusMods.Games.TestFramework` | Base classes for game tests (`AIsolatedGameTest`, `ACyberpunkIsolatedGameTest`). |
| `docs/developers/` | Developer docs (concepts, guidelines, per-game notes), updated for Lilypad. The decision records under `decisions/` are upstream history; superseded ones say so. |
| `docs/users/` | End-user help pages (install, games, features, FAQ). Update them when a change alters what users see. |
| `.github/workflows/` | CI: `clean_environment_tests.yaml` (build + test, Linux and Windows), `pr-builds.yaml` (AppImage + Windows installer, via `build-linux-pupnet.yaml` and `build-windows-pupnet.yaml`; the Windows job also smoke-tests the installed app: database create/reopen, `as-main game folders` game discovery, bundled 7-Zip round trip), `refresh-games-list.yaml`. |
| `.github/dependabot.yml` | Dependabot for NuGet, Cargo and GitHub Actions. Keep it in step with repository changes (see Toolchain). |
| `native/` | Rust workspace. `lilypad_core` is the native library the app loads (C ABI, JSON in and out); see `docs/agents/rust-migration.md`. |
| `native/lilypad_db` | The Rust datom database: the app's database file (`lilypad.db`), reached through `lilypad_core`'s `lp_db_*` functions; see `docs/agents/mnemonicdb-port.md`. |
| `src/NexusMods.Native` | .NET side of the Rust library: generated P/Invoke declarations and safe wrappers. |
| `src/NexusMods.MnemonicDB*`, `src/NexusMods.HyperDuck` | The C# client of the database (from upstream MnemonicDB v0.28.2, archived upstream): models, transaction builder, observers, and HyperDuck, which runs the app's DuckDB queries and maps their results. Storage, reads, the change feed, the `mdb_*` query functions and the schema version run in `native/lilypad_db` and `lilypad_core`. See `docs/agents/mnemonicdb-port.md`. |
| `extern/` | Git submodules. Only `extern/SMAPI` is needed to build. |

Good upstream reading before deep changes: `docs/developers/concepts/0000-immutable-modlists.md`,
`docs/developers/development-guidelines/UsingIFileSystem.md`, `.../DependencyInjection.md`, `.../AddingAGame.md`.

## Build and test

### Toolchain

- Build with the **.NET 11 SDK** (`global.json`: 11.0.100, `rollForward: latestFeature`, so any 11.0.x SDK works
  and a 12 SDK is not picked). CI installs it with `actions/setup-dotnet` from `global.json`. Every project targets
  `net11.0` (set in `Directory.Build.props`).
- Tests run on **Microsoft.Testing.Platform** (MTP): `global.json` selects it for `dotnet test`, which since .NET 10
  can't mix it with VSTest. xUnit v2 projects get MTP from `YTest.MTP.XUnit2` (added in `tests/Directory.Build.props`);
  the TUnit projects set `<UseTUnit>true</UseTUnit>`, and test helper libraries set
  `<IsTestHelperLibrary>true</IsTestHelperLibrary>`. Test projects are executables. `dotnet test` takes
  `--solution`/`--project`, and filters with `--treenode-filter` (understood by both xUnit and TUnit projects; xUnit
  traits are properties). The VSTest `--filter` works only on xUnit projects. There is no
  `Microsoft.NET.Test.Sdk`, `xunit.runner.visualstudio` or coverlet any more.
- Since .NET 10, the SDK warns (NU1510) about package references that the framework already provides
  (`Microsoft.Extensions.*.Abstractions` and similar). Remove such references rather than silencing the warning.
- The CLI uses `System.CommandLine` 3.0.0, which supplies a .NET Standard build for the app's .NET 11 target.
  For CLI package upgrades, run the parser and protocol tests in `NexusMods.CLI.Tests`.
- Linux `linux-x64` publishes (the AppImage) ship their own ICU (`Microsoft.ICU.ICU4C.Runtime.linux-x64`, loaded
  through `System.Globalization.AppLocalIcu` in `src/NexusMods.App/NexusMods.App.csproj`). If you bump that package,
  change the version in the `.csproj` too, or the app aborts at startup.
- All package versions live in `Directory.Packages.props` (central package management). Never put a
  `Version=` on a `PackageReference` in a `.csproj`.
- Dependabot (`.github/dependabot.yml`) ignores major versions of `Microsoft.Extensions.*`,
  `Microsoft.AspNetCore.*`, `System.*` and SourceLink (they follow the .NET major and move with it, as one PR) and
  of `Microsoft.Testing.*` (must match the test platform major that TUnit and `YTest.MTP.XUnit2` use), and ignores
  the ICU package entirely (its version is repeated in the app `.csproj`). Polly is updated in the Microsoft group, because
  `Microsoft.Extensions.Http.Resilience` needs a minimum Polly version (an older Polly fails the build with NU1605). Avalonia major versions are ignored (Avalonia 12 is its
  own migration); `Avalonia.ReactiveUI` and `Avalonia.Controls.DataGrid` are versioned apart from Avalonia and stop at
  older 11.3.x releases. `Avalonia.Controls.TreeDataGrid` stays on 11.1.1, the last MIT release: from
  11.2 it needs a paid Avalonia Accelerate licence (`AvaloniaUI.Licensing` build check), so Dependabot ignores newer
  versions. Dependabot's Avalonia PRs can also add `PackageReference`s for Avalonia to
  `tests/NexusMods.DataModel.Tests`, which doesn't use them (#117, #120): take only the version changes. Cargo 0.x
  minor bumps are breaking, so they arrive as separate PRs; `zip` and `zstd` are grouped because `zip` pins `zstd`'s version. When a change makes a rule here wrong,
  update the Dependabot file in the same PR. Verify a bump builds and tests on .NET 11 before merging it.
- Avalonia's build package (`Avalonia.BuildServices`) sends build statistics to avaloniaui.net from every build.
  `Directory.Build.targets` replaces its `AvaloniaStats` target with an empty one; keep it (no telemetry of any kind).
  `tests/Directory.Build.targets` imports it (a nearer `Directory.Build.targets` hides the root one, so a new one
  must import its parent too), and also removes the hook of Microsoft.Testing.Platform's telemetry extension
  (`Microsoft.Testing.Extensions.Telemetry`, which the test adapters bring in), so test runs send nothing either.
- `NexusMods.UI.Tests` references `Magick.NET-Q16-AnyCPU` directly: the Magick.NET that `Verify.ImageMagick` 3.7.3
  asks for has known vulnerabilities, and newer `Verify.ImageMagick` releases need Verify 31.27 or later, which
  `Verify.Xunit` (xUnit v2, last release 31.12.5) fails with at run time (`MethodAccessException`). Keep Magick.NET
  on a fixed 14.x until the xUnit tests move to `Verify.XunitV3`, then drop the direct reference.
- **Rust** is needed too: `src/NexusMods.Native` runs `cargo build --release` for the library in `native/` on every
  build, so `cargo` must be on the PATH (rustup installs the version pinned in `native/rust-toolchain.toml`). The
  library is copied next to the app like any content file. `-p:LilypadSkipNativeBuild=true` skips Cargo and uses
  whatever is already in `native/target/release`. Rules for Rust code and the C ABI are in
  [`docs/agents/rust-migration.md`](docs/agents/rust-migration.md). Rust crates must have GPL-3.0-compatible
  licences (`native/deny.toml`, checked in CI).
- `NexusMods.Paths` (0.22 on) has its own `ChunkedStream<T>` and a global-namespace `IChunkedStreamSource`. Lilypad
  uses its own `NexusMods.Sdk.IO.ChunkedStream<T>` (it disposes its source), so name it and its interface in full in
  files that also import `NexusMods.Paths`.
- Game folder rescans (`GameLocationsService`) read the disk through the Rust library. A missing game folder is an
  error, and a file or folder that can't be read (such as one on an unmounted drive) keeps its last known state: never
  record either as files the user deleted.
- `GamePath` ignores case, but Linux file systems don't. Code that writes, deletes or backs up game files must spell a
  path the way the disk already does. `native/lilypad_core/src/disk_case.rs` does that; `apply.rs` uses it for every
  path, and C# reaches it through `DiskCasing.Resolve` (`ResolveOnDisk` in `ALoadoutSynchronizer`, for the files a game
  extension writes itself). It refuses `..`, `.` and drive parts: paths come from mods, collections and setup files,
  so whatever reads one from there has to refuse a path that leaves the game folder too.
- Open a link that someone else wrote (a mod page, a collection's text) with `IOSInterop.OpenWebPage`, which opens only
  http and https. The user picks the storage folders, so other files can be in them: delete only what
  `StorageFolder.FindOwnFiles` returns.
- The file store's cleanup (`IGarbageCollectorRunner`) deletes every stored file that no record uses, and every apply
  runs it. Code that stores files and saves the records that use them afterwards must hold it off until the commit:
  `await using var heldOffCleanup = await garbageCollectorRunner.HoldOffAsync();` before the transaction.
- `SortOrder.ParentEntity` stores an entity id inside a number, so a temporary id in it is not replaced on commit.
  Commit the parent first, then write the sort order with the real id.
- Steam games are found by the Rust library (`native/lilypad_core/src/steam.rs`, called from `SteamLocator`).
  GameFinder is still used only for the default Steam folder list and the Windows registry lookup. Steam's text
  `.vdf`/`.acf` files are parsed by `native/lilypad_core/src/vdf.rs`; reuse it rather than writing another parser.
- Checking a Steam game's files (`SteamGameFileVerifier`) never guesses which depot a manifest belongs to: the depot
  and branch of every installed manifest come from the game's `appmanifest_<appid>.acf`, read by
  `steam::installed_app` (`NativeSteam.InstalledApp`). A DLC depot (`dlcappid` in the app manifest, such as
  Phantom Liberty's 2138330) is asked for under the DLC's app id; Steam refuses it under the game's. A manifest the
  app manifest doesn't list is an error. The
  Steam session's retries (`Session._pipeline`) cover network and CDN errors only; a refusal from Steam
  (`SteamRefusedException`: no request code, no depot key) is never retried.
- The file store is in the Rust library (`native/lilypad_core/src/file_store.rs`, on top of `nx.rs` and `nx_write.rs`;
  wrapped by `NativeFileStore`): which archive holds which file, storing, extracting, streams, and removing unused
  files. Every file is checked against its hash, except when read as a stream. `NxFileStore` only passes it streams and
  turns its errors into .NET exceptions. The cleanup gets the hashes in use from `UsedFiles` (C#, it reads the
  database): a new kind of record that keeps a stored file must be added there, or its files are deleted. An archive
  that can't be read or repacked is logged as an error and left alone. Archives already on users' machines were
  written by `NexusMods.Archives.Nx`, which now only the tests use; `NxFileStoreNativeTests` checks that both read each
  other's archives.
- Turn an `AbsolutePath` into a path for the Rust library with `NexusMods.Native.FileSystems.RealDisk.PathOf(path)`,
  never `ToNativeSeparators` or `ToString`: it maps Wine prefix overlay paths (`C:/...`) to where they really are,
  and throws for in-memory file systems instead of handing Rust a path that means something else on disk.
- A game the locators don't find can be added from a folder (My Games page, or CLI `game add-folder`,
  `game check-folder`, `game folders`, `game forget-folder`). `IGameFolderService` / `GameFolderLocator` in
  `NexusMods.Backend` keep only the game id and path (`GameFolder` model); the store, depot manifest ids and Proton
  prefix are read from the folder on every start by `native/lilypad_core/src/game_folder.rs`. A folder that names
  no store gets the store `GameStore.ManuallyAdded`, which has no version ids and no original file list. The app
  keeps one installation per game and store, so an added folder is hidden when a store locator finds the same
  copy.
- `.lpd` setup files are read and written only by the Rust library (`native/lilypad_core/src/package.rs`,
  wrapped by `NexusMods.Native.Packaging.NativePackage`); there is no .NET fallback. The C# side (`Portability/`)
  builds the manifest and decides which files go in. Changing what is stored means bumping
  `LoadoutPackage.CurrentFormatVersion`. Owner's rule (2026-12-08): setup files written by any build from #66 on
  (format version 3 at that point) must keep importing after a format change, converted on import; only older
  versions may be refused with a message. Add a test that imports a file in each older supported version.
  The current version is 4; versions 3 and up are read. Records outside the loadout that its records point to (such as
  a mod's page on Nexus Mods) go into the manifest's `RelatedRecords`; the importer uses this machine's own record of
  the same thing if there is one.
- Import planning is in Rust too (`native/lilypad_core/src/import.rs`, wrapped by `NativeSetupImport`): the format
  version check, matching attributes by name, translating record ids inside values, dropping parts of records that
  point at nothing on this machine, splitting out load orders, listing the file contents the loadout needs, and, on
  Windows, renaming file paths Windows doesn't accept (a Linux setup can hold them). The same path in several records
  gets the same new path, since mods override each other by path; different paths never become the same one. The
  C# importer only downloads mods, restores stored files, and writes the planned values to MnemonicDB (ids of records
  created by the same import are filled in there, from `refs`). Value tags that hold a record id are hard-coded in
  `import.rs` (`Reference`, `Tuple3_Ref_UShort_Utf8I`); a new value tag that holds one must be added to that list.
- The loadout synchronizer's decisions are made by the Rust library (`native/lilypad_core/src/sync_plan.rs`, wrapped by
  `NativeSyncPlanner`): matching the disk, previous and loadout files by path (ignoring case exactly like `GamePath`)
  and the rule table that picks each file's actions. `ALoadoutSynchronizer.BuildSyncTree` returns the decided tree;
  there is no `ProcessSyncTree`. C# still reads the files from MnemonicDB, evaluates the game hooks and sends them as
  flags (`archived` from the file store, `ignored` from `IsIgnoredBackupPath`). The `Signature` and `Actions` enums in
  C# must keep the bit values of the Rust constants.
- SQL that groups or joins game paths uses `path_key(path)` (the Rust `sync_plan::path_key`), never the raw text: two
  spellings of a path that differ in case are one file, exactly as in `GamePath`.
- The actions on the game folder are carried out by `native/lilypad_core/src/apply.rs` (`GameFolderWriter`), straight
  from the file store: backing up, deleting and extracting in one call, and deleting folders that hold no known file
  any more. An apply changes everything or nothing (`folder_change.rs`): new files are written as `.lilypad-<number>-new`,
  old ones are moved aside to `.lilypad-<number>-old`, and a journal in the first file store folder lets
  `GameFolderWriter.Recover` undo an apply that was cut off. Call it before anything scans a game folder, and leave
  those names out of scans. `RunActions` in C# saves the results in the database, and writes the intrinsic files
  (`IIntrinsicFile`), which game support generates.
- Cyberpunk 2077 archives that aren't FOMOD installers are placed by `native/lilypad_core/src/cyberpunk_layout`
  (`NativeCyberpunkLayout`, used by `CyberpunkLayoutInstaller`), a port of the installers of Vortex's Cyberpunk
  extension (V2077 0.13.3). Keep it identical to V2077, quirks included: Vortex-built collections depend on it. Every
  change must keep `fixture_tests.rs` passing (V2077's own 271 examples, `tests/fixtures/v2077_examples.json`).
  Where V2077 asks the user, the plan goes ahead and lists the question in `prompted`; where it refuses, the
  installer throws. The planner asks for file contents with a `needContents` result; the C# side reads them from
  the file store and calls again.
- A collection's named Vortex load orders (`fbLoadOrders`, `CollectionRoot.NamedLoadOrders`) are applied by games that
  implement `IHaveCollectionLoadOrderFiles`: `InstallCollectionJob` installs the files they return in a "Load order"
  group inside the collection, replacing the previous one. Cyberpunk writes `archive/pc/mod/modlist.txt` from
  `cyberpunk2077-archive` (text from `cyberpunk_layout/modlist.rs`, as V2077 writes it).
- Nexus Mods collections keep their Nexus link across export/import: the manifest stores the exporting machine's
  ids of the collection, revision, collection archive and every listed mod (`PackageCollection.Link`); the importer
  finds or downloads the revision (needs Nexus sign-in) and `native/lilypad_core/src/collection_link.rs` matches
  them by slug, revision and mod position. A collection that can't be matched is imported as an editable local
  collection with a warning.
- Steam has one sign-in for every game (`ISteamAccount`, top bar button, CLI `steam login`/`steam status`/`steam logout`).
  SteamKit2 still does the QR sign-in and the Steam connection (`Session`); the saved sign-in (who, until when,
  sign-out) is read and written by `native/lilypad_core/src/steam_account.rs` in `<LocalAppData>/LilypadModManager/steam/auth`.
  Never log or return the token anywhere else.
- GOG sign-in and GOG game file checks are Rust only (`native/lilypad_core/src/gog_account.rs`, `gog_files.rs`, HTTP
  in `http.rs` with ureq + rustls/ring and the platform's certificate store). Sign-in is OAuth in the browser; GOG
  redirects to `nxm://gog-auth`, which the app's link handler passes to `GogAccount`. The saved sign-in is
  `<LocalAppData>/LilypadModManager/gog/auth`; never log or return the tokens anywhere else. File lists come from
  GOG's content-system (generation 2 builds only) and are checked by MD5 (`LocalGameFile.StoreMd5`). One path can
  have several contents (one per language depot); any of them counts as original. GOG hosts are blocked in cloud
  sandboxes, so the real requests are checked only on the owner's machines.
- The database is `native/lilypad_db` (one `redb` file, `<data folder>/Database/lilypad.db`), reached through a
  binary C ABI (`lilypad_core/src/db.rs`, wrapped by `NexusMods.Native.Database.NativeDatabase`); the vendored
  MnemonicDB `DatomStore` only queues transactions and drives read cursors. The history and as-of views
  (`lilypad_db/src/view.rs`), the change feed that observers get (`changes.rs`), the schema version and migration
  log (`schema.rs`) and the DuckDB `mdb_Datoms`/`mdb_<Model>` table functions (`lilypad_core/src/query.rs`) are
  Rust too. `query.rs` calls DuckDB's C API through function pointers the app looks up in the DuckDB library it
  already loads (`DuckDB.GetNativeExport`), so Rust builds no DuckDB of its own; a DuckDB upgrade must keep those
  C API functions. Live queries learn of changes through `TableRevision`s that `QueryEngine.Revise` bumps. There
  is no RocksDB any more. Test
  databases and the game hashes database are MnemonicDB exports (`MDBX`, a zip with `database.mdbx`; the CLI's
  `datamodel export` writes one) that the tests and the app import. The game hashes database is committed in
  `src/NexusMods.Games.FileHashes/Resources/` and embedded at build time.
- Database observers and live queries are isolated (`IsolatedObservable`): one that throws is logged, gets `OnError` and
  loses only its own subscription. Return new observables of the database through it.
- `LoadoutQueries2.RevisionsWithChildUpdates` fires only for entities in `loadouts.TrackedEntitiesForLoadout`. A new kind
  of record that affects a loadout's status or health check must be added there.
- Every type used in a CLI `[Option]` needs an `AddOptionParser`, and every renderable sent to a CLI client an
  `AddRenderable`.
- Never list a saves or settings folder in a game's locations: files in a location are deleted with the loadout or the
  game. Recognise mods by the path of their files, not by a marker that only one installer writes.
- `SortOrderManager` is one per game (transient). A game's installers need the services of `AddFomod()`, so a test that
  registers a game has to call that too.
- `src/NexusMods.Native/NativeMethods.g.cs` is generated by `native/lilypad_core/build.rs` (csbindgen) whenever the
  exported functions change. Commit it; CI fails if it is stale. Never edit it by hand.

### Commands

```bash
git submodule update --init --depth 1 extern/SMAPI
dotnet build NexusMods.App.sln
# same filter as CI: skips tests that need the network or are known flaky
dotnet test --solution NexusMods.App.sln --no-build --treenode-filter "/**[(RequiresNetworking!=True)&(FlakeyTest!=True)]"
# one project / one class while iterating
dotnet test --project tests/NexusMods.Collections.Tests --treenode-filter "/*/*/LoadoutPortabilityTests/*"
# Rust: run from native/
cargo fmt --check && cargo clippy --release --all-targets -- -D warnings && cargo test --release
```

A clean build takes about 3 minutes. Run only the tests you touched while iterating, then the projects around
your change. Leave the full suite to CI.

### Cloud / sandbox sessions (no .NET 11 installer)

The `dot.net` installer hosts and `builds.dotnet.microsoft.com` are blocked in cloud sandboxes, and Ubuntu's apt has
no .NET 11 SDK. Agents have copied the SDK out of Microsoft's container image instead:

1. Fetch the manifest of `mcr.microsoft.com/v2/dotnet/sdk/manifests/<11.0.x>-resolute-amd64` (OCI registry API, no
   login), download its layers from `.../dotnet/sdk/blobs/<digest>` and untar them; the SDK is in `usr/share/dotnet`.
2. Put that folder first on `PATH` and set `DOTNET_ROOT` to it. Nothing else is needed: `dotnet build` and
   `dotnet test` work as on CI.
3. If `data.nexusmods.com` is blocked, the build still works because `games.json` is committed.
4. Rust (`cargo`, `rustup`) is preinstalled in these sandboxes, and crates.io is reachable.
5. `PublishReadyToRun` (crossgen2) gets killed for lack of memory in the sandbox (exit 137); publish without it for
   local checks.
6. To check the Linux AppImage on a system without ICU (like the owner's NixOS, which runs AppImages through
   Gear Lever or `appimage-run`), start the published app under `unshare -m` with `/dev/null` bind-mounted over
   each system `libicu*`. Unhandled exceptions are written as FATAL to
   `~/.local/state/LilypadModManager/Logs/lilypad.main.current.log`.

### Versions and releases

- The app version comes from the git tags: GitVersion (`.gitversion.yml`, run by `pr-builds.yaml`) computes it
  from the newest `vX.Y.Z` tag, and nothing in the repository carries a version number. `main` counts up the
  minor version (`0.6.0` after `0.5.x`); the patch number is only for a fix to a published release.
- Every release needs its `# v<version> <date>` section in `CHANGELOG.md` before it is tagged: the in-app
  changelog reads it, and `ChangelogTests` check it against the newest tag (that is why the test checkout in
  `clean_environment_tests.yaml` fetches the full history). Upstream's changelog is kept in `docs/upstream/`.
- Steps are in `docs/developers/development-guidelines/Processes/ReleaseProcess.md`. Lyrica publishes the
  GitHub prereleases; cloud sessions can't create or edit releases.

### Tests that need secrets or a real game

- Tests that call the Nexus Mods API need `NEXUS_API_KEY` (see `ApiKeyTestHelper`) and are tagged
  `RequiresNetworking`. CI does not run them. Collection install tests for real collections fall in this group.
- Nothing in CI launches a real Cyberpunk 2077. Behaviour on real Windows/Linux machines must be checked by the
  owner; say so in the PR when a change needs it.
- The Library `DownloadsService` lifetime test used to fail intermittently (a completed download could keep the
  inner HTTP job's last status). Fixed in #17; if it fails again, treat it as a real bug.

## Rules for every change

- **No AI attribution anywhere.** No `Co-Authored-By`, `Claude-Session` or similar trailers in commits, no
  "Generated with ..." lines or attribution headers in PR bodies, comments or docs.
- Agents other than Lyrica commit as the owner: `Li <127464386+xlc2022@users.noreply.github.com>`.
  For all work done by Lyrica, use `lyrica-lilypad <354893210+lyrica-lilypad@users.noreply.github.com>`
  as both author and committer, including on merge commits Lyrica creates. This applies to new commits only;
  do not rewrite published history to change the identity.
  Set `git config user.name` / `user.email` in every clone and worktree before the first commit. Environment
  variables can override Git config, so verify both with `git var GIT_AUTHOR_IDENT` and
  `git var GIT_COMMITTER_IDENT` before committing.
- Never push to `main`. Work on a branch and open a PR against `main`. The owner has approved merging green
  PRs; merge with a merge commit (not squash), only when CI is green.
- Keep PRs to one goal. Write the PR body for the owner, who reads it in plain language: what changed for the
  user, how it was tested, what still needs a real-machine check.
- Do not skip, disable or quarantine a test to get CI green, and do not just re-run a failed job. Fix the cause
  at the root, or ask.
- **No fallbacks of any kind** (owner's rule, 2026-12-07): never write code that quietly tries another way when
  something fails. Fix the failure, or report it to the owner. The rule below is the Rust case of this one.
- **No C# fallbacks for Rust code** (owner's rule, 2026-12-07). When logic moves to Rust, the final PR deletes the
  C# implementation: no environment-variable switch back to .NET, no `catch` that quietly runs the old code, no
  "this file system isn't the real disk, so use .NET" gate. Fallbacks hide Rust bugs. A failure of the Rust library
  must surface as an exception or an error in the log. While coding, run parity tests against the old C# code as
  much as you like; the tests that stay in the final PR check the Rust results against expected values (or against
  what the test itself reads from disk), not against a kept copy of the old code.
- Do not reintroduce telemetry, Nexus Mods branding, or upstream release/publishing workflows.
- Leave upstream code style alone in code you don't otherwise change (no drive-by reformatting): it makes
  porting upstream fixes harder and creates merge conflicts for other agents.

## Working in parallel

Several agents may work at once, each in its own clone or worktree. To avoid collisions:

1. **Claim before you start.** Check open PRs and `docs/agents/handoff/` for the same area. Then push your
   branch and open a **draft PR** early, titled with the goal. An open PR is the claim; there is no other lock.
   If someone already holds the area, pick another item or coordinate through their handoff note.
2. **Branch names:** `lilypad/<short-topic>` (for example `lilypad/save-tracking`). Agent tooling may impose its
   own branch name; that is fine as long as one branch = one task.
3. **Write a handoff note** at `docs/agents/handoff/<short-topic>.md` from
   [the template](docs/agents/handoff/TEMPLATE.md) in your first push, and keep it current. One file per task
   means two agents never edit the same note.
4. **Do not edit `docs/agents/STATUS.md` in a feature PR** except to move your own item (one line). Bigger
   rewrites of it go in their own PR. This keeps the shared file from conflicting on every merge.
5. **Hot files** that many tasks touch. Keep edits to them minimal and merge `main` into your branch before
   you open the PR for review:
   - `Directory.Packages.props`, `NexusMods.App.sln`
   - DI registration files (`Services.cs` in each project, `src/NexusMods.App/Services.cs`)
   - localization `.resx` files under `src/NexusMods.App.UI/Resources`
   - `src/NexusMods.Networking.NexusWebApi/games.json` (only the Refresh Games List workflow should change it)
6. **Database schema changes** (new MnemonicDB attributes or models) update the schema snapshot
   `tests/NexusMods.DataModel.SchemaVersions.Tests/Schema.verified.md`. A change that has to rewrite data
   already in a database needs a migration in `src/NexusMods.DataModel.SchemaVersions/Migrations` (numbered files
   registered in that project's `Services.cs`) with a test. Rust
   (`native/lilypad_db/src/schema.rs`) decides which migrations are due and commits each one; the migration
   bodies are C#. The upstream migrations were deleted (#50) because no databases from before Lilypad exist, so
   Lilypad's numbering starts at `_0001_` (`_0001_AddMissingLoadoutGameVersion`). Repairing old data is always a
   migration: never add code to the synchronizer or the readers that keeps tolerating or fixing it on every run.
   A new database is set up at the newest migration without running any. The build with #66 is the first one the owner uses for real (#50 and #61 were
   never deployed), so from then on every change to stored data or to the `lilypad.db` layout must keep existing databases working,
   through a migration. Two branches adding
   migrations at once will clash on the number: say so in your handoff note and renumber onto whichever
   merges first.
7. **Merging main into your branch** is preferred over rebasing once a PR is open. Never force-push a branch
   someone else owns.
8. Running the app: two copies on one machine share the same data folder (`LilypadModManager`) and the
   single-process lock. Use the test framework's isolated game tests instead of launching the app when
   several agents share a machine.

## Handing off

When you stop, whether or not the work is finished:

- Push everything. Unpushed work in a sandbox is lost.
- Update your handoff note: state, what is verified, what is not, next steps, and traps you hit.
- If the work merged, delete your handoff note in that PR (or the next one) and move the item in
  `docs/agents/STATUS.md` to Done with the PR number.
- Lasting knowledge that every future agent needs (a new gotcha, a new command) belongs in this file, not in
  the handoff note.
