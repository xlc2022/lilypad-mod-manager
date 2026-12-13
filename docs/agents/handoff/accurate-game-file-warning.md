# Correct the unavailable game files warning

- **Branch:** `lilypad/accurate-game-file-warning`
- **PR:** draft pending
- **Status item:** reported by Li; not on the standing list
- **Last updated:** 2026-12-12

## Goal

Report an unavailable original DLL without incorrectly claiming that Apply or Play cannot work.

## Decisions

Keep the existing file checks and deployment rules. No version migration or changes to the installed game and OptiScaler.

## State

- Li confirmed that Apply and Play launch Cyberpunk with the standalone OptiScaler installation.
- The synchronizer only logs `WarnOfUnableToExtract`; the Health Check is not an execution gate.
- Moving code to Rust: not applicable.

## Next steps

1. Run the focused diagnostic regression and verify the correction on Linux and Windows CI.

## Files and areas touched

Shared file hashes diagnostic, Cyberpunk diagnostic test and Health Check help.

## Traps and open questions

This does not verify the individual DLL hashes or promise that switching loadouts preserves externally installed files.
