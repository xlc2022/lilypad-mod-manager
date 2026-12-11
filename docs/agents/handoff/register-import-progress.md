# Show the setup import progress dialog

- **Branch:** `lilypad/register-import-progress`
- **PR:** draft, linked by the branch
- **Status item:** none (reported regression)
- **Last updated:** 2026-12-11

## Goal

Show the existing progress dialog while a setup (`.lpd`) import is running.

## Decisions

Use the existing view registration pattern with the view model interface. Do not change the importer or dialog behavior.

## State

The new headless regression test reproduced the missing-service exception and empty overlay host without the registration. It passes with the registration, along with the three existing overlay view-model tests. A full import on a real game installation is outside the headless check. No Rust change.

## Next steps

Run PR checks and merge when green.

## Files and areas touched

`src/NexusMods.App.UI/Services.cs` (shared DI registration) and the UI overlay tests.

## Traps and open questions

The view locator uses the model’s declared interface, not its concrete type.
