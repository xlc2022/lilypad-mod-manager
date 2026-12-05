# Cancellation test fixture race

- **Branch:** `lilypad/cancellation-test-race`
- **PR:** #11
- **Status item:** CI reliability follow-up to PR #9
- **Last updated:** 2026-12-04

## Goal

Keep the job cancellation assertions reliable without changing how production jobs are cancelled.

## Decisions

- Work from `main`, which already pins System.Reactive 7.0.0, rather than adding more changes to the Dependabot branch.
- This test fix is separate from the first binary preview.

## State

- [PR #9 Windows CI](https://github.com/xlc2022/lilypad-mod-manager/actions/runs/47406639344/job/145298851676) failed `Should_Cancel_All_Active_Jobs`: one task returned normally instead of throwing `OperationCanceledException`.
- `WaitForCancellationJob` used to signal readiness and then potentially exit normally before its first `YieldAsync`. The deterministic pre-cancellation regression reproduced the missing `OperationCanceledException` with the old helper.
- The updated helper checks cancellation through `YieldAsync` before its first delay and every iteration after that. Existing assertions are unchanged.

## Next steps

1. Verify the backend suite and Windows/Linux CI, then merge only if green.

## Files and areas touched

Backend job test infrastructure and job cancellation tests. No production, packaging, or schema changes.

## Traps and open questions

This is distinct from the Ubuntu downloads timeout and missing extraction paths observed on PR #10.
