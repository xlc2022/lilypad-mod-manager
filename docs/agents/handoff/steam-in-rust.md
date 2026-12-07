# One Steam sign-in for every game

- **Branch:** `claude/project-thread-uv4q7d`
- **PR:** see the open PR for this branch
- **Status item:** none (new owner request, 2026-12-07)
- **Last updated:** 2026-12-07

## Goal

One Steam sign-in that every Steam game uses, with a visible place to sign in and out (top bar).

## Decisions

- Owner first chose "all of Steam in Rust", then: "We can keep using SteamKit2." SteamKit2 keeps the QR sign-in and
  the Steam connection; the saved sign-in moved to Rust (`steam_account.rs`).
- Owner: UI work by a Fable worker using the design skills (ux-copy, accessibility-review).
- The saved sign-in keeps the old path and JSON shape, so an existing sign-in keeps working.
- Next PR (owner): GOG sign-in and file check, in Rust.

## State

- Done and verified: Rust tests (`cargo test steam_account`), `NativeSteamAccountTests`, `SteamAccountTextTests`,
  `TopBarSteamAccountTests`, `StoreGameFileVerifierTests`; app starts under Xvfb; `steam logout` deletes the file.
- Not verified: a real QR sign-in, a rejected/expired token, the QR window and dialogs on a real desktop.

## Next steps

1. Owner checks on a real machine; then delete this note.

## Files and areas touched

`native/lilypad_core/src/steam_account.rs`, `src/NexusMods.Native/Steam/NativeSteamAccount.cs`,
`src/NexusMods.Networking.Steam` (`SteamAccount`, `Session`, `Services`, CLI), `src/NexusMods.Abstractions.Steam`,
top bar and My Games UI, `src/NexusMods.App.UI/Steam`.

## Traps and open questions

- `Session` resolves sign-in state from `SteamAccount`; `SteamAccount` resolves `ISteamSession` lazily (cycle).
