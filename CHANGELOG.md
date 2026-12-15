# Changelog

Lilypad Mod Manager's preview releases, newest first. The app's **View changelog** menu shows the section of the
running version. Releases are on [GitHub](https://github.com/xlc2022/lilypad-mod-manager/releases). The changelog
of the upstream Nexus Mods app, which Lilypad is forked from, is kept in
[docs/upstream/CHANGELOG.md](docs/upstream/CHANGELOG.md).

# v0.5.3 2026-12-15

Fixes and hardening after v0.5.2, mostly around what Apply can and cannot restore.

- **A health check no longer calls a modded game folder broken (#102).** What the Health Check called the critical
  *Missing Game Files* is now a warning called **Original Game Files Unavailable**: it says Lilypad has no usable
  copy of the original contents for those files, so Apply may leave them missing or modified, and that it does not
  determine whether the game can launch. It no longer tells you to repair the installation to clear it — a store
  repair can overwrite changes a mod or another tool made on purpose. The diagnostic keeps its id.
- **Setups imported before v0.5.0 are healed on startup (#103).** A setup imported before the game-version fix could
  be stored without a game version, which crashed launching it. The first Lilypad database migration now gives those
  loadouts the unknown version on the next start, instead of relying on the loadout being applied first. This runs
  by itself when the database opens; nothing to back up or reset.
- **Windows file-name repair moved into the import engine (#103).** Repairing file paths a Linux setup holds that
  Windows refuses in a file name now happens in the native import plan rather than in the importer, so the warning
  and the repaired paths are decided in one place. The behaviour is the same as in v0.5.0.
- **Help covers the launch failure message (#103).** The FAQ explains the "Game failed to start" message, the two
  common causes of its `0xC0000139` code and what to try for each.

### Compatibility

- The `.lpd` setup format is unchanged (format 3): setups exported by v0.5.0 and v0.5.1 still import, and nothing
  needs re-exporting.
- Existing databases are migrated in place on first start; no reset is needed.

# v0.5.2 2026-12-12

- **A friendly message when a game fails to start (#99).** If launching a game fails, Lilypad now explains what
  likely went wrong instead of just closing. On Windows, a first launch of a fresh install most often needs the
  game's license agreement accepted once; that message points there first and suggests verifying the game files
  otherwise. Other failures show the game's exit code.
- **Applying shows its status again (#100).** While a loadout is being applied, the Apply card now shows
  `Applying...` from the start instead of an empty bar until the first progress update arrives.
- **Nexus Mods sign-in no longer crashes right after login (#97).** The sign-in overlay now closes on the UI
  thread, which fixes a crash that could appear as soon as sign-in finished.
- **The setup import progress dialog appears (#98).** The cancellable import progress dialog from v0.5.1 now
  shows on every machine; its view was not registered, so the dialog could be skipped.

### Compatibility

- The `.lpd` setup format and the app database (`lilypad.db`) are unchanged; no reset or re-export is needed.

# v0.5.1 2026-12-10

- **Setup imports show progress and can be cancelled (#92).** The import dialog shows progress while a setup is
  being imported, so you can tell it is still working or cancel it if you need to stop.

# v0.5.0 2026-12-09

**New version numbers.** Releases now count up the minor version: after `0.0.4` comes `0.5.0`, and the next
release is `0.6.0`. The patch number is only for a fix to a published release (`0.5.1`). `0.5.0` sorts after every
`0.0.x` release, so an installed `0.0.x` build sees it as the newer version.

### What's new since v0.0.4

- **Cyberpunk 2077 reads its patch from the game (#87).** The game card shows the patch read from
  `Cyberpunk2077.exe`, on Windows and on Linux/Proton, instead of looking the version up in the frozen store-version
  database. If the executable can't be read, Lilypad asks you to repair the installation rather than guessing a
  version.
- **Setup files carry that patch (#87).** A new `.lpd` export records the exporting machine's Cyberpunk patch; if the
  executable can't be read, export stops with repair guidance. Import compares it with the receiving machine's
  executable (`2.5` and `2.50` match, `2.51` differs). A different or unreadable patch on the receiving machine
  warns and never blocks the import.
- **Rename a loadout (#88).** A pencil button on each My Loadouts card renames the loadout in place. Its mods, letter
  badge and applied state stay as they were.
- **Name an imported setup (#88).** After you pick an `.lpd` file, Lilypad asks for the new loadout's name, filled in
  from the file. Cancel stops the import before anything is downloaded or created.
- **Changelog menu.** **View changelog** now opens this file instead of the upstream Nexus Mods app's changelog.

### Compatibility

- The `.lpd` setup format is unchanged (format 3): files exported by v0.0.3 and v0.0.4 still import, and files from
  v0.5.0 import in v0.0.4. Format 1 (v0.0.1) and format 2 are still refused.
- Setup files exported before v0.5.0 carry the version stored with the loadout, not the patch read from the game
  (an unknown version was stored as `0.0.0`). Importing one into v0.5.0 compares that value with the game's patch
  and may warn; nothing handles `0.0.0` specially. Re-export setups with v0.5.0.
- The app database (`lilypad.db`) and app data folders are the same as in v0.0.3 and v0.0.4; no reset is needed.
- A setup import downloads mods in parallel. On earlier builds, two downloads from the same Nexus Mods page
  could each add a record for it, so the loadout page and card could list (and count) that page more than
  once. This build resolves each page once, so an import shows the same count on every machine. Databases
  from earlier builds that already hold such duplicates are not repaired; start from a fresh database.

# v0.0.4 2026-12-09

Launch crash fixes (Windows game discovery #82, loadouts without a game version #85) and repair of Windows-invalid
file names when importing a setup (#84).

# v0.0.3 2026-12-08

The app database moved to `lilypad.db` (no migration from v0.0.2); all app data lives under `LilypadModManager`.

# v0.0.2 2026-12-07

Second preview.

# v0.0.1 2026-12-06

First preview.
