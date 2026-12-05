# First binary preview

- **Branch:** `lilypad/preview-build`
- **PR:** #10
- **Status item:** First GitHub binary preview (release preparation)
- **Last updated:** 2026-12-04

## Goal

Build a Windows x64 setup and Linux x64 AppImage from the same exact reviewed `main` commit. Stage a GitHub draft prerelease with the compiled packages and checksums; leave publication to the owner.

## Decisions

- Keep using the existing PupNet workflows; build only, with no publishing or signing automation.
- Use `v0.0.1` as the first GitHub prerelease tag, matching the existing `0.0.1` version embedded in both packages.

## State

- Verified that `main` at `92f508a9ad0a6667b8bfe889bbf17644f49e603f` passed clean-environment tests on Windows and Linux ([run](https://github.com/xlc2022/lilypad-mod-manager/actions/runs/47404604003)). There are no existing tags or GitHub releases.
- On the original `main`, manual dispatch returned HTTP 422 because the packaging workflow had no `workflow_dispatch` trigger. PR builds alone are not release builds.
- This PR adds manual builds from `main` only: Windows x64 setup and Linux x64 AppImage, with unsigned binaries and 14-day artifact retention. It also fixes package-facing metadata that still named the upstream project as publisher or linked to its support pages.

## Next steps

1. Check both PR packaging jobs and the Windows/Linux test matrix for the exact PR head. Merge with an owner-authored merge commit only after green checks.
2. Dispatch `gh workflow run pr-builds.yaml --ref main` and verify the run's `headSha` is the chosen merge commit. Download only the two artifacts bearing that SHA.
3. Check the Inno payload and AppImage runtime/payload, write `SHA256SUMS`, and stage a `v0.0.1` draft prerelease with the packages and corresponding source. Verify the target, hashes, and no public tag.

## Files and areas touched

`.github/workflows/pr-builds.yaml`, both reusable PupNet workflows, app packaging metadata, and this note. No schema work.

## Traps and open questions

Packaging and CI do not exercise browser `nxm://` handoff in an installed desktop session or launch a real Cyberpunk installation.
