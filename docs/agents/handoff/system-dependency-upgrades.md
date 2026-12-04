# Port the System dependency upgrades on .NET 9

- **Branch:** `lilypad/system-dependency-upgrades`
- **PR:** Draft replacement for Dependabot #4 (see branch's open PR)
- **Status item:** Housekeeping — Dependabot PR #4
- **Last updated:** 2026-12-04

## Goal

Upgrade System.CommandLine to 3.0.0, System.Reactive to 7.0.0, and System.Linq.Async to 7.0.1 without changing the supported runtime or CLI behavior.

## Decisions

- Keep .NET 9 and central package management. Do not change or merge #4 during the port.
- Verify each dependency independently before testing the combined change.

## State

- Verified on #4: Linux AppImage and Windows packaging compile failures in `NexusMods.SingleProcess` (removed CommandLine beta APIs); the Linux/Windows clean-test matrix jobs were cancelled, not failed.
- Verified published NuGet assets: CommandLine has a .NET Standard 2.0 build, Reactive a .NET 8 build, and Linq.Async a .NET Standard 2.1 build with the `System.Linq.AsyncEnumerable` compatibility package as a dependency.
- Porting and compatibility tests not started.

## Next steps

1. Reproduce the focused CLI build failure on .NET 9 and establish baseline CLI behavior.
2. Port CLI wiring and check Rx/Ix compatibility in isolation, then run focused tests and CI.

## Files and areas touched

`Directory.Packages.props` (hot file), `src/NexusMods.SingleProcess`, app startup and CLI tests; Rx/Ix call sites only as needed.

## Traps and open questions

NuGet target compatibility alone does not prove API or runtime compatibility with the rest of the graph. Test both old and new code paths before making the draft ready.
