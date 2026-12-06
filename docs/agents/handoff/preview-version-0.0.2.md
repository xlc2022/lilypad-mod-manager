# Build preview packages as v0.0.2

- **Branch:** `lilypad/preview-version-0.0.2`
- **PR:** #31 (draft claim; mark ready to trigger packaging)
- **Status item:** None; release preparation
- **Last updated:** 2026-12-06

## Goal

Build Windows x64 and Linux x64 preview packages with version 0.0.2 and the exact source commit embedded. Stage them in an unpublished draft; leave v0.0.1 unchanged.

## Decisions

The manual packaging workflow has no version input. Change only the version it passes to both packagers; manual packaging still runs only on `main` and never publishes or tags.

## State

- Both workflow calls now pass `0.0.2`. No application code changed. Local YAML parsing and the version-only workflow diff passed.
- PR packaging, the Windows/Linux test matrix, and post-merge release builds are not yet verified.

## Next steps

1. Verify packaging and tests on the PR. The test path filter excludes this workflow-only change, so dispatch Clean Environment Tests on the PR branch.
2. Once green and merged, dispatch packaging and tests on `main`; verify both runs use the exact merge commit. Verify and attach the binaries, source and checksums to the unpublished draft.

## Files and areas touched

`.github/workflows/pr-builds.yaml` and this handoff. No hot files or migrations.

## Traps and open questions

Check effective author and committer, not only local Git configuration. Do not publish the draft or push a tag while preparing it.
