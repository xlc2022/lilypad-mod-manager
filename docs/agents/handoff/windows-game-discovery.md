# Restore Windows game discovery at startup

- **Branch:** `lilypad/windows-game-discovery`
- **PR:** #82
- **Status item:** Release regression; not listed separately.
- **Last updated:** 2026-12-09

## Goal

Windows should reach My Games without failing to construct the standard game locators. Keep the user's existing database and configuration.

## Decisions

Exercise the installed app's `as-main game folders` command in packaging CI. It calls the same game registry as desktop activation and does not require a GUI session or a real installed game.

## State

- The regression-only [Windows setup job](https://github.com/xlc2022/lilypad-mod-manager/actions/runs/48351344086/job/148472580532) created and reopened the database, then failed in `GameRegistry.LocateGameInstallations` because DI could not resolve `GameFinder.RegistryUtils.IRegistry` for `SteamLocator`.
- The fix registers GameFinder's Windows registry service for Steam, GOG and Epic. Linux registrations are unchanged.
- Rust migration: not applicable.

## Next steps

1. Confirm the same installed-app smoke passes with the Windows registration restored and that the full PR suite is green.

## Files and areas touched

The Windows packaging workflow and the Windows branch of the Backend game locator composition (hot file: `src/NexusMods.Backend/ServiceExtensions.cs`).

## Traps and open questions

A successful headless check does not prove a desktop window renders or establish discovery of real installed games. Do not change an existing release or tag as part of this PR.
