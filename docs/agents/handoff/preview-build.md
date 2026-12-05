# First binary preview

- **Branch:** `lilypad/preview-build`
- **PR:** draft claim
- **Status item:** First GitHub binary preview (release preparation)
- **Last updated:** 2026-12-04

## Goal

Build a Windows x64 setup and Linux x64 AppImage from the same exact reviewed `main` commit. Stage a GitHub draft prerelease with the compiled packages and checksums; leave publication to the owner.

## Decisions

- Keep using the existing PupNet workflows; build only, with no publishing or signing automation.
- Use the existing `0.0.1` package version baseline for the first preview.

## State

- Verified that `main` at `92f508a9ad0a6667b8bfe889bbf17644f49e603f` passed clean-environment tests on Windows and Linux ([run](https://github.com/xlc2022/lilypad-mod-manager/actions/runs/47404604003)). There are no existing tags or GitHub releases.
- Neither package workflow can currently be dispatched from `main`; PR builds alone are not release builds.

## Next steps

1. Add build-only dispatch and check the package-facing metadata. Validate the PR before building the preview.
2. Build from the exact merged commit, examine both packages, and stage a draft with hashes and source provenance.

## Files and areas touched

`.github/workflows/pr-builds.yaml`, app packaging metadata, and this note. No schema work.

## Traps and open questions

Packaging and CI do not exercise browser `nxm://` handoff in an installed desktop session or launch a real Cyberpunk installation.
