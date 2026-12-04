# Status and roadmap

Shared view of what is done and what is open. Feature PRs only move their own line here; see
[AGENTS.md](../../AGENTS.md#working-in-parallel). Work in progress is tracked by open PRs and
[handoff notes](handoff/README.md), not in this file.

Last reviewed: 2026-12-04.

## Done

| Item | PR |
| --- | --- |
| Rebrand to Lilypad Mod Manager, remove telemetry, clean up READMEs | #1 |
| Trim CI to Linux + Windows build/test and PR builds; commit `games.json` with a weekly refresh; pin .NET 9 in CI; fix game-test teardown crash | #2 |
| Lilypad app icon | #3 |
| One-file setup export/import (`.lilypad`): UI buttons on loadout cards, CLI `loadout export / import / inspect-export` | #5 |

## Open, in priority order

1. **Cyberpunk 2077 save tracking.** Know which saves belong to which setup so the same save can be played on
   another machine. Starting points: saves are deliberately unmanaged today (see the commented-out
   `LocationId.Saves` in `src/NexusMods.Games.RedEngine/Cyberpunk2077/Cyberpunk2077Game.cs`, kept out to avoid
   deleting saves). Saves live in `%USERPROFILE%/Saved Games/CD Projekt Red/Cyberpunk 2077` on Windows and in
   the Proton prefix on Linux. Any design must never delete or overwrite a save without the user asking.
2. **Same-setup fingerprint (cross-machine build verification).** A hash of the built game folder (and the
   loadout it came from) that can be compared between machines and stored with an export. A mismatch
   **warns, never blocks**.
3. **Re-link imported Nexus collections.** Imported collections currently become editable local collections;
   the manifest already records slug and revision so a later version can restore the link for update checks.
4. **"Embed all mods" option in the export UI.** The CLI has `--embed-all`; the app does not offer it yet.
5. **Real-machine check of export/import** on the owner's Windows and Linux Cyberpunk installs (needs the
   owner; agents cannot do this).

## Housekeeping

- Dependabot PRs are open against `main`. Check that a bump builds on .NET 9 and does not touch the
  `System.CommandLine` pin before merging.
- The app's OAuth client id is upstream's (`nma`) and could be revoked; personal API key login is the fallback.
