# Linux AppImage crash on launch (missing ICU)

- **Branch:** `claude/project-thread-vm51kr`
- **PR:** see the open PR for this branch
- **Status item:** none (bug fix on the v0.0.1 preview)
- **Last updated:** 2026-12-06

## Goal

The Linux AppImage starts on systems that have no system ICU library, such as NixOS running it through
`appimage-run` or Gear Lever.

## Decisions

- Bundle ICU (app-local ICU) instead of switching on invariant globalization. Invariant mode would change
  string sorting/formatting and drop UI translations on every platform; app-local ICU keeps behaviour the same.
- Only `linux-x64` publishes get it. Windows, dev builds and tests keep the system ICU.

## State

- Cause verified: the owner's coredump stack (three nested static constructors, then a fail-fast abort) matches
  .NET's "Couldn't find a valid ICU package" fail-fast. Reproduced with the v0.0.1 AppImage on Ubuntu by hiding
  the system `libicu*` in a private mount namespace (`unshare -m` + bind-mount `/dev/null` over each file): exit 134
  with that message. nixpkgs' `appimageTools` FHS environment lists no `icu` package.
- Fix verified the same way: a local `dotnet publish -r linux-x64 --self-contained -p:PublishSingleFile=true`
  ships `libicu*.so.72.1.0.3` next to the binary, the embedded runtimeconfig has
  `System.Globalization.AppLocalIcu = 72.1.0.3`, and the app starts under Xvfb with system ICU hidden.
- Not verified: the real NixOS machine. Another missing library could show up next.

## Next steps

1. After merge, rebuild the AppImage (PR Builds workflow) and have the owner try it on NixOS.

## Files and areas touched

`src/NexusMods.App/NexusMods.App.csproj`, `Directory.Packages.props` (hot file, one line), `AGENTS.md` (one bullet).

## Traps and open questions

- The ICU package version and `LilypadAppLocalIcuVersion` in the `.csproj` must match, or startup aborts.
- The AppImage grows by about 38 MB uncompressed.
