# One Steam sign-in for every game, with Steam in Rust

- **Branch:** `claude/project-thread-uv4q7d`
- **PR:** draft
- **Status item:** none (new owner request, 2026-12-07)
- **Last updated:** 2026-12-07

## Goal

One Steam sign-in that every Steam game uses, with a visible place to sign in and out. Everything that talks to
Steam (QR sign-in, the Steam connection, reading game file lists) moves from SteamKit2 to the Rust library.

## Decisions

- Owner (2026-12-07): "Work in Rust"; on a decision card chose "All of Steam in Rust, one PR" over a staged move.
- Owner: UI work is done by a Fable worker using the design skills.
- The saved sign-in keeps the old path and JSON shape (`<LocalAppData>/LilypadModManager/steam/auth`,
  `{"Username","RefreshToken"}`) so an existing sign-in keeps working.
- Downloading game file contents (SteamKit2 chunk download, `ISteamSession.GetFileStream`) is not ported: nothing
  in the app uses it.

## State

- Not started: everything.

## Next steps

1. Rust `steam_auth.rs` (QR sign-in over the Steam Web API, saved sign-in), `steam_cm.rs` (Steam connection
   over WebSocket), `steam_manifest.rs` (depot manifests from the CDN).

## Files and areas touched

`native/lilypad_core`, `src/NexusMods.Native`, `src/NexusMods.Networking.Steam`, `src/NexusMods.Abstractions.Steam`,
top bar and My Games UI. Hot files: `Directory.Packages.props` (SteamKit2 removed), `src/NexusMods.App/Services.cs`.

## Traps and open questions

- Nothing in CI can sign in to Steam. The owner must check sign-in and a file check on a real machine.
