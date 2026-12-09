# Name loadouts in My Loadouts

- **Branch:** `lilypad/loadout-naming`
- **PR:** open for review; not to be merged without the owner's go-ahead.
- **Status item:** Not listed.
- **Last updated:** 2026-12-09

## Goal

Rename a loadout in place from its My Loadouts card, and choose the loadout's name when importing a setup file.

## Decisions

- Owner asked for both changes in one PR. Renaming keeps the loadout id, short name (badge letter), mods and
  applied state; no CLI, `.lpd` format or release changes.
- One prompt (`LoadoutNamePrompt`) serves both: prefilled, trimmed, a blank name asks again, Cancel returns null.
- Import asks for the name first; Cancel stops before the version prompt and before `LoadoutImporter.Import`.
  #87's rule stays: games with `IHaveInstalledGameVersion` are never asked for a version.

## State

- Done and verified locally: `LoadoutNamingTests` (UI.Tests, 6) and `RenameLoadoutTests` (DataModel.Synchronizer.Tests, 3).
- Not verified: the dialogs and card button on a real desktop; persistence across a real app restart (tests read
  the committed database, they don't reopen it).

## Next steps

1. Owner review; check the Rename button and import prompt on Windows and Linux.

## Files and areas touched

- `ILoadoutManager.RenameLoadout`, `LoadoutManager`; loadout card view/view models; `GameLoadoutsSectionEntryViewModel`
  import flow; `Pages/MyLoadouts/LoadoutNamePrompt.cs`; hot files `Language.resx` / `Language.Designer.cs`; user docs
  `Loadouts.md`, `SetupFiles.md`.

## Traps and open questions

- None open.
