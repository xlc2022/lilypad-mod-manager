# Status and roadmap

Shared view of what is done and what is open. Feature PRs only move their own line here; see
[AGENTS.md](../../AGENTS.md#working-in-parallel). Work in progress is tracked by open PRs and
[handoff notes](handoff/README.md), not in this file.

Last reviewed: 2026-12-06.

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
| Move to .NET 11 (SDK 11, all tests on Microsoft.Testing.Platform) | #53 |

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
4. **Real-machine check of export/import and the fingerprint check** on the owner's Windows and Linux Cyberpunk
   installs (needs the owner; agents cannot do this).

## Housekeeping

- Stepwise Rust migration: plan in [rust-migration.md](rust-migration.md); steps 0 and 1 done (#18), step 2
  (game folder rescans in Rust) done (#21), step 3 (`.lpd` setup files read and written in Rust) done (#22).
  Step 5 (Steam library detection in Rust) done (#26). Step 6 (Nx file store) done: reading (#27) and writing
  (#29). Step 4 (7z/zip) was dropped by the owner on
  2026-12-07: extraction stays on the bundled `7zz`. Loadout engine decisions (sync rule table and tree
  building) moved to Rust (#41); the acting half (`RunActions`) is still C#.
- Verify Dependabot bumps on .NET 11 before merging. For `System.CommandLine`, also run the CLI tests.
- The app's OAuth client id is upstream's (`nma`) and could be revoked; personal API key login is the fallback.
