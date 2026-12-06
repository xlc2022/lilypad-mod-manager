# Check game files with Steam

- **Branch:** `claude/project-thread-fhqvlb`
- **PR:** see the open PR from this branch (follows #15)
- **Status item:** none (follow-up to #15, asked for by the owner)
- **Last updated:** 2026-12-06

## Goal

For a Steam version the frozen hash database doesn't know, ask Steam which files are original, both when the
game is added and after every Steam patch, so patched files never land in External Changes.

## Decisions

- Owner chose a Steam sign-in (QR code) over guessing (decision card, 2026-12-06).
- `IStoreGameFileVerifier` (Abstractions.Loadouts.Synchronizers), implemented by `SteamGameFileVerifier`
  (DataModel/GameFiles). It reads the installed manifest IDs (locator IDs), finds their depots in Steam's
  product info, fetches the manifests through `ISteamSession`, and SHA-1s files whose size matches. Matches
  become `LocalGameFile`s with a new optional `StoreSha1`, so unchanged files aren't read again.
- Records are never dropped for a file still on disk: that would make the next sync delete it.
- After a patch (`UpdateLocatorIds`), the check runs only if already signed in; it never shows a QR code
  from a sync. Not signed in: recorded files that changed are taken as the patch's (heuristic fallback).
- UI: Add game on an unknown Steam version offers "Sign in to Steam" (QR window, `SteamQrCodeAuthHandler`),
  falls back to the fresh-install question. A Steam-confirmed folder gets the normal Clean folder dialog.
- `Session` now cancels each QR code's token when it's replaced or the login ends, and resets after a
  cancelled login, so a later attempt shows a new code.

## State

- Verified: `StoreGameFileVerifierTests` (fake Steam session) and `UnknownGameVersionTests`; Synchronizer,
  DataModel, Collections, SchemaVersions, RedEngine and CLI test projects pass locally.
- Not verified: real Steam sign-in and manifest download (needs the owner's account), the QR window's look.

## Next steps

1. Owner: try Add game on the real install and scan the QR code.

## Files and areas touched

`Session.cs` (Networking.Steam), `ALoadoutSynchronizer.cs`, `LocalGameFile.cs`, new verifier files,
`MyGamesViewModel.cs`, new `App.UI/Steam/SteamQrCodeAuthHandler.cs`. Hot files: `src/NexusMods.App/Services.cs`,
`src/NexusMods.DataModel/Services.cs` (one line each), `App.UI.csproj` (QRCoder reference). No migration.

## Traps and open questions

- Calling `ReindexState` and then removing a game-file record in the same sync makes the synchronizer delete
  the file (previous state still has it, the loadout no longer does).
- Stub locator IDs double as Steam app IDs in tests, so they must fit a `uint`.
- The Steam refresh token is stored in `LilypadModManager/steam/auth` under local app data (upstream code).
