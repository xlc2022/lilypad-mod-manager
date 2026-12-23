# Status and roadmap

Shared view of what is done and what is open. Feature PRs only move their own line here; see
[AGENTS.md](../../AGENTS.md#working-in-parallel). Work in progress is tracked by open PRs and
[handoff notes](handoff/README.md), not in this file.

Last reviewed: 2026-12-09.

## Done

| Item | PR |
| --- | --- |
| Rebrand to Lilypad Mod Manager, remove telemetry, clean up READMEs | #1 |
| Trim CI to Linux + Windows build/test and PR builds; commit `games.json` with a weekly refresh; pin .NET 9 in CI; fix game-test teardown crash | #2 |
| Lilypad app icon | #3 |
| One-file setup export/import (`.lpd`): UI buttons on loadout cards, CLI `loadout export / import / inspect-export` | #5 |
| Port System.CommandLine 3.0.0, System.Reactive 7.0.0, and System.Linq.Async 7.0.1 on .NET 9; replaces Dependabot #4 | #8 |
| Manual preview package build from `main` (unsigned Windows x64 setup, Linux x64 AppImage) and Lilypad packaging metadata; first prerelease `v0.0.1` built from it | #10 |
| Make backend job cancellation tests deterministic (fixes a Windows CI race) | #11 |
| Recognise game versions newer than the frozen file hash database (ask "fresh install?", never offer Clean folder on unknown versions) | #15 |
| Check game files with Steam (QR sign-in) when adding a game and after Steam patches | #17 |
| Rust core library (`native/`, steps 0 and 1 of the Rust plan) and the same-setup fingerprint: stored in exports, "check setup" button on loadout cards, CLI `loadout fingerprint / compare-export` | #18 |
| Add a game from a folder (My Games button, CLI `game add-folder / check-folder / folders / forget-folder`); replaces upstream's unused "manually added game" hack | #25 |
| Imported Nexus collections keep their Nexus Mods link (update checks work); setup import planning moved to Rust; setup format 3 | #33 |
| Delete the disabled telemetry code; Nexus Mods links no longer carry campaign parameters | #39 |
| One Steam sign-in for every game (top bar button, CLI `steam status / logout`); saved sign-in read and written in Rust | #34 |
| GOG sign-in (top bar button) and GOG game file checks by MD5, all in Rust | #35 |
| Delete upstream database compat: the 9 upstream schema migrations, their legacy test databases, and 4 record types only old databases held | #50 |
| Linux AppImage fixes for NixOS: bundle ICU, fix the crash on window close, log unhandled exceptions as FATAL | #13, #14 |
| Preview packages `v0.0.2`, `v0.0.3`, and `v0.0.4` (version passed by the manual packaging workflow) | #31, #49, #81 |
| Switch to minor-version releases from `0.5.0`; Lilypad's own `CHANGELOG.md` for the in-app changelog (upstream's kept in `docs/upstream/`) | #89 |
| Remove the C# fallbacks around the Rust library | #36 |
| Fix the test host crash when the database closes during load order updates | #38 |
| Loadout engine decisions (sync rule table and tree building) in Rust | #41 |
| Database (MnemonicDB) ported to Rust on `redb`; RocksDB removed ([mnemonicdb-port.md](mnemonicdb-port.md)) | #43, #44, #45, #48 |
| Keep all app data (file hashes database, temp folder) under `LilypadModManager`; no `NexusMods.App` folder | #51 |
| Dependabot for NuGet, Cargo and GitHub Actions, with ignore rules for runtime-versioned packages | #52, #59 |
| Move to .NET 11 (SDK 11, all tests on Microsoft.Testing.Platform, StrawberryShake 16.8) | #53 |
| Observe Backend failure test states before the worker starts | #71 |
| Steam file check reads each manifest's depot and branch from the app manifest (fixes the hang adding Cyberpunk) | #72 |
| Steam file check asks for DLC depots under the DLC's app id (Phantom Liberty) | #73 |
| Selectable, copyable diagnostic and dialog text; copy button on code blocks (Steam launch options) | #75 |
| Restore the Windows registry service for the Steam/GOG/Epic locators (fixes the v0.0.4 startup crash); the Windows installer smoke now runs installed game discovery | #82 |
| Fix the launch crash on loadouts without a game version; the import asks for an unknown version | #85 |
| Remove a deleted loadout's saved orders without racing a background update or showing a misleading exception dialog | #90 |
| Read Cyberpunk's installed patch from `Cyberpunk2077.exe` for the game card and setup files | #87 |
| Rename loadouts in place and name imported setups | #88 |
| List a Nexus Mods mod page once per setup import (parallel downloads no longer add it twice) | #91 |
| Review follow-ups: migration 1 gives loadouts without a game version the default one; Windows file name repair on import moved to Rust; launch failure message for every store | #103 |
| Bug audit: apply no longer mistakes unreadable or missing folders for deleted files, respects file name casing on Linux and keeps user changes; loadout copies and mod updates keep their order; resumed downloads restart when a server can't resume | #122 |
| Cleanup of the file store waits for downloads, installs, applies and imports to finish saving, so it can't delete their files; it keeps library files that aren't archives and CLI game file backups | #124 |
| The rest of the file store (index, streams, cleanup of unused files) moved to Rust; the `NexusMods.App.GarbageCollection*` projects are gone | #126 |
| Applying a loadout (backing up, deleting and extracting files, tidying folders) moved to Rust; nothing is deleted if a file to extract isn't stored | #127 |
| Code read, part 1: an apply changes everything or nothing, also when the app is killed; nothing is written outside the game folder; links can't run commands on Windows; uninstall deletes only Lilypad's own files | #128 |
| Code read, part 2: FOMOD installs keep their own choices; collections, setup files (format 4) and order rules; replaced original game files are always kept; undo touches only its own loadout; failed downloads and installs are listed; the text editor keeps unsaved text | #129 |
| Code read, part 3: per-game support, database, startup and command line, Nexus Mods and store sign-ins, downloads, windows and settings; saves and settings are no longer game locations (migration 3) | #PRNUM |

## Open, in priority order

1. **Cyberpunk 2077 save tracking.** Know which saves belong to which setup so the same save can be played on
   another machine. Starting points: saves are deliberately unmanaged today (see the commented-out
   `LocationId.Saves` in `src/NexusMods.Games.RedEngine/Cyberpunk2077/Cyberpunk2077Game.cs`, kept out to avoid
   deleting saves). Saves live in `%USERPROFILE%/Saved Games/CD Projekt Red/Cyberpunk 2077` on Windows and in
   the Proton prefix on Linux. Any design must never delete or overwrite a save without the user asking.
2. **Tune the same-setup fingerprint on real machines.** The Cyberpunk exclude list
   (`Cyberpunk2077Game.SetupFingerprintExcludes`) is a first guess; files the owner sees reported as different
   for a harmless reason belong there. Possible follow-up: store the expected fingerprint at import so the check
   runs automatically after the first apply, without picking the setup file again.
3. **"Embed all mods" option in the export UI.** The CLI has `--embed-all`; the app does not offer it yet.
4. **Real-machine checks** on the owner's Windows and Linux Cyberpunk installs (needs the owner; agents cannot
   do this): export/import and the fingerprint check, and the Rust database (install a collection, sync, undo,
   export/import, screens updating live), and applying in Rust (add and remove a mod, then apply).

## Housekeeping

- Rust migration: see the status table in [rust-migration.md](rust-migration.md). Every planned step is done
  or dropped.
- Verify Dependabot bumps on .NET 11 before merging. For `System.CommandLine`, also run the CLI tests.
- The app's OAuth client id is upstream's (`nma`) and could be revoked; users can also sign in with a personal API key.
