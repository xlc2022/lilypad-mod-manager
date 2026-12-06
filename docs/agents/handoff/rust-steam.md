# Find Steam games with the Rust library (Rust plan step 5)

- **Branch:** `claude/project-thread-td01uz` (agent tooling's name)
- **PR:** (draft, number added after opening)
- **Status item:** Housekeeping, Rust migration step 5
- **Last updated:** 2026-12-06

## Goal

`SteamLocator` finds Steam, its library folders and the installed games (paths, depot manifest ids, Proton
prefix, launch options) through Rust instead of GameFinder.

## Decisions

- Owner (2026-12-06): do step 5 now ("Let's do steam library detection"); step 4 (7z/zip) not started.
- The .NET side still picks the candidate Steam folders through GameFinder's `SteamLocationFinder` (default
  paths, then the Windows registry), so the search order is unchanged. Rust reads every file.
- GameFinder stays as the fallback: non-real file systems, native failures, `LILYPAD_MANAGED_STEAM=1`.
- A folder counts as Steam if it has `config/libraryfolders.vdf` (what GameFinder needs) or
  `steamapps/libraryfolders.vdf`; libraries from both are read.
- The VDF parser is `vdf.rs`, shared with the "add a game by folder" work (draft PR 25). The file is identical
  on both branches, so the merge is trivial.
- Restored an upstream regression: since upstream's Nov 2025 "Rework" commit, `SteamLocator` built the Proton
  data provider but never put it in the result, so on Linux REDmod deploy silently did nothing and the Wine
  diagnostics never ran. Both the Rust and the GameFinder path now set it.

## State

- Done and verified: Rust tests in `steam.rs` (both libraryfolders formats, app manifest with u64 manifest ids,
  several libraries, a broken manifest, duplicates, Proton prefix, launch options). `NativeSteamLocatorTests` in
  `NexusMods.DataModel.Synchronizer.Tests` builds a Steam installation in a temp folder and checks the Rust path
  returns exactly what GameFinder returns (paths, locator ids, platform, prefix, DLL overrides).
- Not verified: a real Steam on Windows (registry path) and on NixOS/Flatpak; REDmod deploy through Proton now
  that the provider is set.

## Next steps

1. Owner: open the app on Windows and Linux and check Cyberpunk is still found (Settings > Games).

## Files and areas touched

`native/lilypad_core/src/{steam.rs,vdf.rs,lib.rs}`, `src/NexusMods.Native/{LilypadCore.cs,NativeMethods.g.cs,Steam/}`,
`src/NexusMods.Backend/Games/Locators/SteamLocator.cs`. No hot files, no schema migration.

## Traps and open questions

- GameFinder's default Steam paths on Linux include `$XDG_DATA_HOME/Steam`, which isn't under `HomeDirectory`:
  tests that fake a home folder must map `KnownPath.XDG_DATA_HOME` too, or they write into the real one.
