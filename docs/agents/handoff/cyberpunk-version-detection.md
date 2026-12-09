# Cyberpunk 2077 installed patch version

- **Branch:** `lilypad/cyberpunk-version-detection`
- **Status item:** Game-card version display for post-freeze builds
- **Last updated:** 2026-12-09

## Goal

Show the installed patch on the Cyberpunk 2077 card and use it for new setup file exports and import warnings, including on pinned Proton/Steam installs.

## Decisions

- The executable's Windows PE product version is the only source for the card and setup patch comparison. Failed reads show a repair message on the card, prevent export without a version, and warn without blocking import. No fallback sources or manifest aliases. Stored loadout versions, sync and file hash behavior, and other games are unchanged.
- [RED4ext's paired Steam logs](https://github.com/wopss/RED4ext/issues/171) show distinct product versions for 2.5 and 2.51; its `Image.cpp` reads the fixed product version, not the internal file build number. Rust reads that resource on both desktop platforms.

## State

- The pinned 2.5 installation reproduced `Version: Unknown`, with `No Steam manifests found for locator metadata` in Lilypad's log.
- Synthetic resource fixtures reproduce both documented product version layouts; they contain no game binaries. Rust release tests, formatting, Clippy, and `cargo deny check licenses` passed. The 16 MTP `LilypadCoreTests` passed using the built test executable directly (`dotnet test` misconstructed its working directory with an absolute `--artifacts-path` on SDK 11.0.100).
- Before the setup change, four focused regressions failed: exports wrote the store version and didn't reject an unreadable executable. After the change all 13 `LoadoutPortabilityTests`, all 16 `LilypadCoreTests`, and the .NET 11 app build passed on Linux.
- Real Cyberpunk desktop verification is still needed.

## Next steps

1. Run the PR artifact on the pinned install under Proton and check the Cyberpunk card shows `2.5`.
2. Export a setup, then import it on Windows to check that same patches don't warn and different patches warn without blocking.

## Files and areas touched

The Game Widget, Cyberpunk game support, the SDK installed-version hook, Rust PE resource reading and its native bindings, setup file export/import and user docs. No schema or generated hash resources.
