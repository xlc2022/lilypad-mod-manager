# Install Vortex-built Cyberpunk collections the way Vortex does

- **Branch:** `claude/project-thread-xlub87` (agent tooling name; one task per branch)
- **PR:** first PR: Cyberpunk fallback collection folder (open); later PRs: Rust layout planner, runtime files, archive load order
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

- Done and verified: `Cyberpunk2077Game.GetFallbackCollectionInstallDirectory` returns the game folder
  (`Cyberpunk2077SynchronizerTests.CollectionModsWithoutAnInstallerGoToTheGameFolder`; RedEngine tests pass).
- Not started: Rust layout planner; runtime-file exclusion; archive load order.
- Moving code to Rust? Not yet: the planner PR replaces `SimpleOverlayModInstaller`, `FolderlessModInstaller` and
  `AppearancePresetInstaller` outright (no C# path left). `RedModInstaller` and FOMOD stay.

## Next steps

1. Rust layout planner in `native/lilypad_core` (JSON in/out like the other modules), porting V2077's
   `installers.layouts.ts` and the `installer.*.ts` detection order; tests from V2077's `test/` cases.
2. Keep `r6/cache/modded/**` and log folders out of the disk index for Cyberpunk (`GamePathFilter` in
   `Cyberpunk2077Synchronizer`), checking what REDmod deploy (which writes `r6/cache/modded` before launch) needs.
3. Archive load order: `archive/pc/mod/modlist.txt` as a Cyberpunk sort order, filled from a collection's
   `fbLoadOrders` (Vortex FBLO, see Vortex `src/renderer/src/extensions/file_based_loadorder/collections/loadOrder.ts`);
   also read the collection's REDmod `loadOrder`.

## Files and areas touched

`src/NexusMods.Games.RedEngine/Cyberpunk2077/Cyberpunk2077Game.cs`,
`tests/Games/NexusMods.Games.RedEngine.Tests/Cyberpunk2077SynchronizerTests.cs`, `docs/users/games/Cyberpunk2077.md`.

## Traps and open questions

- Nexus Mods hosts are blocked in cloud sessions; the collection page was read from a saved copy the owner sent.
  Its `collection.json` (mod list, install modes, load orders) hasn't been seen yet.
