# Name loadouts in My Loadouts

- **Branch:** `lilypad/loadout-naming`
- **PR:** Draft claim for review; do not merge without direction.
- **Status item:** Not yet listed.
- **Last updated:** 2026-12-09

## Goal

Rename a loadout in place from its card and choose a name when importing a setup file in My Loadouts.

## Decisions

- Li wants both changes in one PR. Keep the existing loadout identity, mods and applied state; no CLI, compatibility, or release changes.

## State

- Traced the existing card, collection naming dialog and import version prompt. Implementation and tests pending.

## Next steps

1. Add a shared loadout naming prompt and connect it to the card and GUI import.

## Files and areas touched

- My Loadouts cards and `.lpd` import flow, loadout name update, UI tests and user docs.

## Traps and open questions

- Check the import flow against #87 if it lands first. No changes to that branch.
- Reuse the .NET SDK and dependency caches; disk space is shared.
