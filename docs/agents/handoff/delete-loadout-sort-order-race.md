# Keep load-order updates from racing loadout deletion

- **Branch:** `lilypad/delete-loadout-sort-order-race`
- **Status item:** Loadout deletion and saved load-order cleanup
- **Last updated:** 2026-12-09

## Goal

Remove a loadout and its saved load orders without showing a misleading error or touching any other loadout, including when the removed loadout came from a setup file.

## Decisions

- The item-change and owner-removal observers can run independently. Check ownership and order revisions when writing rather than assuming delivery order.
- An order deleted before a pending save reaches the database is not an error. Do not write stale sort items or create another order. Remove every matching order on owner removal, including duplicates left by older builds.
- No changes to builds already distributed, release metadata, tags, database schema, or setup-file format.

## State

- The focused test on the v0.5.0 draft code (`d99dff5e5`) reproduced the same `Current TxId: Tx:0` error and showed a delayed item update can recreate a deleted owner's order.
- Local Linux checks passed: 40 RedEngine tests and 14 setup portability tests, including stale saves, duplicate cleanup, preserving another loadout, and deleting a named `.lpd` import while retaining its source.
- Requires Windows/Linux CI and review on the final branch; the desktop dialog was traced to the error log sink, not reproduced in a Windows desktop session.

## Files and areas touched

Sort-order transactions and observer cleanup, the Cyberpunk REDmod order, setup import's load-order write, RedEngine and portability tests, and the loadouts doc. No schema changes.
