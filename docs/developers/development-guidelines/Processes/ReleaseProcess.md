# Release Process

Lilypad has no release schedule. Preview builds are made by hand from `main`, which is kept releasable: every
change goes through a pull request with green CI.

## Version numbers

Previews `0.0.1` to `0.0.4` counted up the patch number. From `0.5.0` on, each release counts up the **minor**
version (`0.5.0`, `0.6.0`, ...), and the patch number is only for a fix to a published release (`0.5.1`). The
major version stays `0` while Lilypad is a preview. Tags are `v<version>`.

The app compares versions as `System.Version` (the update check sorts release tags with `ReleaseTagComparer`), so
`0.5.0` is newer than every `0.0.x`. Never reuse a version number or go back to a lower one.

The version number lives in the **git tags**, not in the repository: [GitVersion](https://gitversion.net)
computes it from the newest `vX.Y.Z` tag with the rules in [`.gitversion.yml`](https://github.com/xlc2022/lilypad-mod-manager/blob/main/.gitversion.yml)
(minor increment on `main`). There is no version-bump pull request any more — nothing in the repository carries
a version number to keep in step. A commit tagged `vX.Y.Z` builds exactly `X.Y.Z`; an untagged commit builds the
next version with a prerelease label (a pull request build gets something like `0.6.0-PullRequest42.3`), which is
fine for previews because a preview never sorts above the release it previews.

## Making a release

1. Add the release's section to `CHANGELOG.md` (`# v<version> <date>`; the app's **View changelog** menu reads
   that file from `main` and opens the section of the running version) and merge it through a pull request.
2. Tag that `main` commit `v<version>` and push the tag. The tag is the only place the release version is
   written down; GitVersion turns the tagged commit into exactly that version.
3. Run the **PR Builds** workflow (`pr-builds.yaml`) manually on the release tag (for example,
   `gh workflow run pr-builds.yaml --ref v0.6.0`). Its first job checks that GitVersion returns the tag's version
   and that the changelog has a matching section. The packager jobs build the unsigned Windows x64 installer
   and the Linux x64 AppImage from the tagged commit, embedding that version. The workflow never creates
   tags or publishes releases. The artifacts are named `LilypadModManager-<commit>-Windows-Setup` and
   `LilypadModManager-<commit>-Linux-AppImage`, and the files in them already carry their release names,
   `LilypadModManager-<version>-windows-x64-setup.exe` and `LilypadModManager-<version>-linux-x64.AppImage`
   (set with PupNet's `-o` in `build-windows-pupnet.yaml` and `build-linux-pupnet.yaml`), so they can be
   attached without renaming.
4. Check that both packages were built from the intended commit and carry the release version, then create the
   GitHub release by hand (prerelease, tag `vX.Y.Z`), attaching the packages, the source and checksums.

Pull request builds also make a Windows zip (`LilypadModManager-<version>-windows-x64.zip`, artifact
`LilypadModManager-<commit>-Windows-Archive`), with a prerelease label in the version. Local PupNet runs
without `-o` name their files after `PackageName` in `src/NexusMods.App/app.pupnet.conf` (`LilypadModManager`);
pass the version with `-v` (`gitversion --show-variable SemVer`, or `MajorMinorPatch` for Inno Setup), because the
`AppVersionRelease` there is only a placeholder default for runs without `-v`. New Windows installs go to
`<Programs>\Lilypad Mod Manager` (`SetupGroupName`); an update keeps the folder of the install it replaces.

## What needs a real machine

CI never starts a real game. Before calling a preview good, the owner checks it on Windows and on Linux
(NixOS, through Gear Lever or `appimage-run`): the app starts and closes cleanly, finds the games, and applies
a loadout.