# Rust foundation and same-setup fingerprint

- **Branch:** `claude/project-thread-td01uz` (agent tooling's name)
- **PR:** see the open PR titled "Add the Rust core library and the same-setup fingerprint"
- **Status item:** Open item 2 (same-setup fingerprint) and steps 0 and 1 of [the Rust plan](../rust-migration.md)
- **Last updated:** 2026-12-06

## Goal

The app ships a Rust library, and uses it to fingerprint the game folder: an export stores the fingerprint, and on
another machine a button (or CLI verb) says whether that machine's game folder has exactly the same files.

## Decisions

- Owner chose "Skip to the fingerprint": steps 0 and 1 of the plan in one PR.
- One in-process `cdylib` (`native/lilypad_core`), C ABI, JSON in and out, csbindgen-generated declarations.
- Fingerprint covers the `Game` location only. AppData (graphics settings) differs per machine by design.
- Scans reuse the app's disk-state hashes when size and modification time match, so only changed files are read.
- Differences warn and never block (project rule). Compare is manual: card button or `loadout compare-export`.
- Cyberpunk leaves out logs, crash dumps, REDmod deploy output, the compiled redscript bundle and Cyber Engine
  Tweaks' own settings (`Cyberpunk2077Game.SetupFingerprintExcludes`). This list is a first guess.

## State

- Done and verified: Rust unit tests (`cargo test`), .NET parity tests in `tests/NexusMods.Native.Tests`
  (xxHash3 equal to `System.IO.Hashing` for all input sizes, modification time agreement, compare, progress,
  errors), `LoadoutPortabilityTests` export/compare tests, Linux single-file publish contains `liblilypad_core.so`.
- Done but not verified: Windows build and installer (CI only), the card button (no UI test), the CLI verbs
  (not run end to end), real Cyberpunk folders on the owner's machines.
- Not started: storing the expected fingerprint at import so the check runs without picking the file again.

## Next steps

1. Owner: export from one machine, import and apply on another, press the check button on the loadout card.
   Any file listed as different that is expected to differ goes into the Cyberpunk exclude list.
2. Consider an automatic check after the first apply of an imported loadout.

## Files and areas touched

`native/`, `src/NexusMods.Native`, `tests/NexusMods.Native.Tests`, `src/NexusMods.Collections/Portability`,
`src/NexusMods.Abstractions.Games/IHaveSetupFingerprintExcludes.cs`, `Cyberpunk2077Game.cs`, loadout card UI.
Hot files: `NexusMods.App.sln` (two projects added), `src/NexusMods.Collections/Services.cs` (one line),
`Language.resx` and `Language.Designer.cs` (new strings at the end), the three build workflows. No schema change.

## Traps and open questions

- `dotnet sln add` rewrites the whole solution file (adds x86/x64 configurations). Edit it by hand instead.
- csbindgen does not emit Rust `const`s; the status codes are repeated in `LilypadCore.cs`.
- The progress callback runs on Rust worker threads; it must never throw (the wrapper swallows exceptions).
