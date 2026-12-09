# Build preview packages as v0.0.4

- **Branch:** `lilypad/preview-v0.0.4`
- **PR:** Draft pending first push
- **Status item:** Preview packages
- **Last updated:** 2026-12-08

## Goal

Build Windows and Linux preview packages with the same `0.0.4` version.

## Decisions

Keep the existing packaging workflow and release mechanics. No application code changes.

## State

- Done but not verified: both packager inputs set to `0.0.4`.
- Rust move: not applicable.

## Next steps

1. Run PR packaging and clean Windows/Linux tests; merge only after green checks.
2. Dispatch packaging and tests again against the merged main SHA for release verification.

## Files and areas touched

`.github/workflows/pr-builds.yaml` and this note only.

## Traps and open questions

The test workflow's PR path filter excludes packaging-only edits; dispatch it explicitly.
