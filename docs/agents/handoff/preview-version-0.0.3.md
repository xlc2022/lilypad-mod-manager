# Build preview packages as v0.0.3

- **Branch:** `lilypad/preview-version-0.0.3`
- **PR:** Draft claim
- **Status item:** None; release preparation
- **Last updated:** 2026-12-07

## Goal

Stage an unpublished v0.0.3 prerelease with exact-commit Windows and Linux binaries, recursive source and checksums.

## Decisions

The manual workflow has no version input. Change only the two packager arguments. Manual packaging remains main-only and never tags or publishes.

## State

This claim records scope only. No application or schema changes.

## Next steps

1. Set both packager arguments to `0.0.3`. Mark the PR ready for packaging and dispatch Clean Environment Tests on the branch (the test path filter excludes a packaging-only change).
2. After green CI and a merge commit, dispatch both workflows on main. Verify both use the same exact commit, then verify and stage the four files in an unpublished prerelease.

## Files and areas touched

`.github/workflows/pr-builds.yaml` and this handoff. No hot files or migrations.

## Traps and open questions

Do not create a public tag, publish a release, or change either prior release. Confirm the commit identity with `git var`.
