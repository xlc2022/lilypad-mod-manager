# Release Process

Lilypad has no release schedule. Preview builds are made by hand from `main`, which is kept releasable: every
change goes through a pull request with green CI.

## Building preview packages

1. Set the version in `.github/workflows/pr-builds.yaml` (the `AppVersion` of both packager jobs) and
   merge that change through a pull request.
2. Run the **PR Builds** workflow (`pr-builds.yaml`) manually on `main` (`workflow_dispatch`). It builds the
   unsigned Windows x64 installer and the Linux x64 AppImage from the exact `main` commit, and keeps the
   artifacts for 14 days. It never creates tags or publishes releases. The artifacts are named
   `LilypadModManager-<commit>-Windows-Setup` and `LilypadModManager-<commit>-Linux-AppImage`, and the files in
   them already carry their release names, `LilypadModManager-<version>-windows-x64-setup.exe` and
   `LilypadModManager-<version>-linux-x64.AppImage` (set with PupNet's `-o` in `build-windows-pupnet.yaml` and
   `build-linux-pupnet.yaml`), so they can be attached without renaming.
3. Check that both packages were built from the intended commit, then create the GitHub release by hand
   (prerelease, tag `vX.Y.Z`), attaching the packages, the source and checksums. Only the owner publishes
   releases.

Pull request builds also make a Windows zip (`LilypadModManager-<version>-windows-x64.zip`, artifact
`LilypadModManager-<commit>-Windows-Archive`). Local PupNet runs without `-o` name their files after
`PackageName` in `src/NexusMods.App/app.pupnet.conf` (`LilypadModManager`). New Windows installs go to
`<Programs>\Lilypad Mod Manager` (`SetupGroupName`); an update keeps the folder of the install it replaces.

## What needs a real machine

CI never starts a real game. Before calling a preview good, the owner checks it on Windows and on Linux
(NixOS, through Gear Lever or `appimage-run`): the app starts and closes cleanly, finds the games, and applies
a loadout.
