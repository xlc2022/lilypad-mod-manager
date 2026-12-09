# Restore Windows game discovery at startup

- **Branch:** `lilypad/windows-game-discovery`
- **PR:** Windows game discovery startup fix
- **Status item:** Release regression; not listed separately.
- **Last updated:** 2026-12-09

## Goal

Windows should reach My Games without failing to construct the standard game locators. Keep the user's existing database and configuration.

## Decisions

Exercise the installed app's `as-main game folders` command in packaging CI. It calls the same game registry as desktop activation and does not require a GUI session or a real installed game.

## State

- The released startup failure reaches `GameRegistry.LocateGameInstallations` and reports that the Windows Steam locator cannot resolve `GameFinder.RegistryUtils.IRegistry`.
- The first change adds the installed-game-discovery smoke test against the unfixed app.
- Rust migration: not applicable.

## Next steps

1. Confirm the Windows installer smoke reproduces the failure, then restore the missing Windows registry dependency and verify the same smoke passes.

## Files and areas touched

The Windows packaging workflow and the Windows branch of the Backend game locator composition (hot file: `src/NexusMods.Backend/ServiceExtensions.cs`).

## Traps and open questions

A successful headless check does not prove a desktop window renders or establish discovery of real installed games. Do not change an existing release or tag as part of this PR.
