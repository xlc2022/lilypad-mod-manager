# Observe all failed job states in the Backend test

- **Branch:** `lilypad/job-state-observation`
- **PR:** draft pending
- **Status item:** v0.0.3 rebuild test blocker
- **Last updated:** 2026-12-08

## Goal

Keep the Backend exception test checking all three lifecycle states without depending on when the job's worker starts.

## Decisions

Keep the fix separate from the game hash fixture PR. Leave production job behavior unchanged unless evidence shows a production bug.

## State

- Done and verified: Ubuntu Actions job `147152603146` recorded two states instead of three, but did not print their values.
- Not started: controlled reproduction and test fix.
- Moving code to Rust: not applicable.

## Next steps

1. Force the worker to reach `Running` before observation and record which state was missed.

## Files and areas touched

`tests/NexusMods.Backend.Tests/Jobs/Unit/JobStateTransitionTests.cs` (planned).

## Traps and open questions

`Begin` registers the job before queuing the worker; a subscriber attached after `Begin` may see only the latest status.
