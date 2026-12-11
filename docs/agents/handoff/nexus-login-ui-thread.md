# Keep Nexus Mods login overlay changes on the UI thread

- **Branch:** `lilypad/nexus-login-ui-thread`
- **Status item:** Login overlay thread affinity (reported after v0.5.1)
- **Last updated:** 2026-12-11

## Goal

Keep changes to the login overlay on Avalonia's UI thread when the Nexus Mods OAuth job finishes. Do not change the OAuth flow.

## State

- The hosted service starts before Avalonia configures ReactiveUI. Its job subscription captured the old scheduler. A headless regression confirmed that closing a completed login job changed the overlay status from a worker thread.
- The service now selects Avalonia's dispatcher scheduler explicitly. The reported stack did not identify the specific `TextBlock`; real browser sign-in remains a manual check.

## Next steps

Run the focused regression and review Windows and Linux CI before merging.

## Files and areas touched

`src/NexusMods.App.UI/Overlays/Login/` and the UI overlay tests.
