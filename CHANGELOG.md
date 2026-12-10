# Changelog

Lilypad Mod Manager's preview releases, newest first. The app's **View changelog** menu shows the section of the
running version. Releases are on [GitHub](https://github.com/xlc2022/lilypad-mod-manager/releases). The changelog
of the upstream Nexus Mods app, which Lilypad is forked from, is kept in
[docs/upstream/CHANGELOG.md](docs/upstream/CHANGELOG.md).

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
