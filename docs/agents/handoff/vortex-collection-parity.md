# Install Vortex-built Cyberpunk collections the way Vortex does

- **Branch:** `claude/project-thread-xlub87` (agent tooling name; one task per branch)
- **PR:** #77, #78 (merged): fallback folder, Rust layout planner. Third PR: runtime files (this branch). Later: archive load order
- **Status item:** none yet (new work from the owner's request to install the "NCR - CORE 2.5" collection)
- **Last updated:** 2026-12-08

## Goal

Big Vortex-built Cyberpunk 2077 collections (the owner's target: NCR - CORE 2.5, slug `rcuccp`, 445 mods) end up
with every file where Vortex's Cyberpunk extension (V2077) would put it, with no dialogs during the install.

## Decisions

- Owner confirmed (2026-12-08): port V2077's install layouts (about 25 installers, GPL-3.0,
  github.com/E1337Kat/cyberpunk2077_ext_redux, v0.13.3) to Rust as a layout planner: file list in, destination
  per file out. The C# Cyberpunk installers apply its result. Vortex's own test cases are the parity reference.
- Owner agreed (2026-12-08): files the game and frameworks rewrite on every launch (redscript output in
  `r6/cache/modded`, logs) stay out of loadouts and External Changes, like Mod Organizer 2. Otherwise a loadout
  or setup file can put back a stale compiled script cache after a game patch or on another machine.
- Collection mods no installer recognises go to the game folder as they are (V2077's fallback layout, which
  curators tell users to accept silently). Done in the first PR via `GetFallbackCollectionInstallDirectory`.

## State

- #77 merged: `GetFallbackCollectionInstallDirectory` returned the game folder. The planner PR removes it again:
  `CyberpunkLayoutInstaller` handles every archive (V2077's own fallback layout is part of the port), so the
  collection fallback can't be reached for Cyberpunk any more.
- Planner PR: `native/lilypad_core/src/cyberpunk_layout` (tree.rs = V2077's FileTree, installers.rs = the
  pipeline and every installer, mod_info.rs = mod name from the archive name), `lp_cyberpunk_layout_plan`,
  `NativeCyberpunkLayout`, `CyberpunkLayoutInstaller`. Deleted: `RedModInstaller`, `SimpleOverlayModInstaller`,
  `FolderlessModInstaller`, `AppearancePresetInstaller` and their tests.
- Verified: all 271 V2077 examples (`cargo test`), RedEngine tests (35), Collections, Synchronizer, DataModel and
  FOMOD test projects.
- Not verified: a real NCR install on the owner's machine.

## Next steps

1. Runtime files (this PR): `Cyberpunk2077Synchronizer.IsRuntimeFile` is the `GamePathFilter` (logs, dumps,
   `r6/cache/modded`, `r6/cache/final.redscripts.bk`). Not filtered on purpose: `r6/cache/final.redscripts` (a game
   file), `tools/redmod/**` (REDmod DLC files), CET's per-machine json/ini/sqlite3 (user settings).
2. Archive load order (fourth PR): owner was asked on a card (modlist.txt file vs. an editable load order page);
   the modlist.txt file was built as the recommended option. Not done: the collection's REDmod `loadOrder` into
   the existing REDmod sort order; an archive load order page, if the owner picks it.

## Files and areas touched

`native/lilypad_core/src/cyberpunk_layout/`, `native/lilypad_core/tests/fixtures/`, `src/NexusMods.Native/Games/`,
`src/NexusMods.Games.RedEngine/ModInstallers/`, `Cyberpunk2077Game.cs`, RedEngine tests, Cyberpunk docs.

## Traps and open questions

- Nexus Mods hosts are blocked in cloud sessions; the collection page was read from a saved copy the owner sent.
  Its `collection.json` (mod list, install modes, load orders) hasn't been seen yet.
- REDmod folders are now named from `info.json` (`mods/<name>`, dots to underscores), not from the archive's
  folder, as in V2077. The test archive `several_red_mods.7z` had sound files without `.wav`, which V2077 refuses;
  they were renamed (and `info.json` updated) so it is a valid REDmod. RedModDeployTool snapshots changed names only.
- V2077 counts an empty directory listed without a trailing separator as a file; Lilypad's file lists hold files
  only, so one fixture entry was dropped (see `fixture_tests.rs`).
- Loose docs next to loose `.archive` files go to `archive/pc/mod` too (V2077's "other" archive layout).
