# Lilypad names for CI build artifacts and packages

- **Branch:** `claude/project-thread-v8bn2x`
- **PR:** draft
- **Status item:** none (small owner request)
- **Last updated:** 2026-12-08

## Goal

PR builds and preview builds come out with Lilypad names instead of upstream's `NexusMods.App-...` names.

## Decisions

- Artifacts: `LilypadModManager-<commit>-{Windows-Setup,Windows-Archive,Linux-AppImage,Linux-Archive}`.
- Files inside use the release names from the getting-started page
  (`LilypadModManager-<version>-windows-x64-setup.exe`, `LilypadModManager-<version>-linux-x64.AppImage`), set with
  PupNet `-o`, so releases need no renaming.
- `PackageName = LilypadModManager` and `SetupGroupName = Lilypad Mod Manager` (new Windows install folder; Inno
  Setup keeps the old folder on update because the AppId is unchanged).
- Not in this PR: the executable name (`NexusMods.App.exe`), process name, `StartupWMClass` and log file names.
  Renaming them touches the uninstaller and existing installs; asked the owner.

## State

- Done: workflow and `app.pupnet.conf` changes, release process doc.
- Verified only by the PR Builds run on this PR; no local PupNet run.

## Next steps

1. Check the PR Builds run's artifact and file names, then merge.

## Files and areas touched

`.github/workflows/build-{linux,windows}-pupnet.yaml`, `src/NexusMods.App/app.pupnet.conf`,
`docs/developers/development-guidelines/Processes/ReleaseProcess.md`.

## Traps and open questions

None yet.
