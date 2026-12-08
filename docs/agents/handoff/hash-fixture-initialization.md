# Initialize the test game hash database once

- **Branch:** `lilypad/hash-fixture-initialization`
- **PR:** draft claim
- **Status item:** v0.0.3 rebuild test blocker
- **Last updated:** 2026-12-08

## Goal

Remove a test fixture race that blocked the Windows suite on the v0.0.3 rebuild candidate. No app code or release state changes.

## Decisions

Use a focused test to overlap two initial requests at a controlled archive import boundary, before changing the fixture. Keep the existing database view assertions intact.

## State

- Windows Clean Environment Tests run `47965568874` on `25cca7579` failed in `StubbedFileHasherService.SetupDb` during a dictionary write.
- Reproduction in progress. No Rust migration.

## Next steps

1. Verify overlapping calls fail against the current fixture.
2. Fix initialization and verify the regression and database view tests locally, then require green Windows and Linux CI.

## Files and areas touched

The `StubbedFileHasherService` test helper and its regression test in `NexusMods.DataModel.Tests`.

## Traps and open questions

Package smoke tests passed on the previous pin; they do not exercise this shared fixture.
