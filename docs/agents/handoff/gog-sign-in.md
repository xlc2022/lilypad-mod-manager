# GOG sign-in and GOG game file check

- **Branch:** `claude/project-thread-uv4q7d`
- **PR:** see the open PR "Sign in to GOG and check GOG game files"
- **Status item:** store sign-ins (follow-up to PR #34, Steam)
- **Last updated:** 2026-12-07

## Goal

One GOG sign-in for the whole app (top bar button), and the same "which files are the game's own" check for GOG
copies that Steam copies got in PR #17: on add and after GOG updates.

## Decisions

- Owner: GOG goes in its own PR after Steam; implement in Rust unless it needs an outside library (it doesn't:
  plain OAuth and JSON over HTTPS).
- Owner: no C# fallbacks for code moved to Rust. MD5 hashing and all GOG requests are Rust only.
- Epic: no sign-in planned (no public file-list API).

## State

- Done and verified: Rust unit tests (`cargo test --release`, gog_account/gog_files/http/index md5), C#
  `GogGameFileVerifierTests` (fake file list source, real MD5 hashing through Rust), UI tests `TopBarGogAccountTests`,
  `GogAccountTextTests`, `GogSignInFlowTests`.
- Not verified: real GOG requests (auth.gog.com, content-system.gog.com, cdn.gog.com are blocked in the sandbox),
  the `nxm://gog-auth` redirect on Windows and Linux, a real GOG Cyberpunk folder.

## Next steps

1. Owner checks sign-in and a GOG game folder on a real machine.
2. Optional: CLI `gog status` / `gog logout` like the Steam verbs.

## Files and areas touched

`native/lilypad_core/src/{http,gog_account,gog_files,index,lib}.rs`, `native/deny.toml`, `src/NexusMods.Native/Gog`,
`src/NexusMods.Networking.GOG`, `src/NexusMods.Abstractions.GOG/IGogAccount.cs`,
`src/NexusMods.DataModel/GameFiles/GogGameFileVerifier.cs`, `LocalGameFile.StoreMd5` (optional attribute, no
migration), top bar UI, `src/NexusMods.App.UI/Gog`. Hot files: `DataModel/Services.cs`, `Networking.GOG/Services.cs`,
`Directory.Packages.props` untouched, `native/Cargo.lock`.

## Traps and open questions

- One path can have different sizes and MD5s per language depot: keep all variants, compare MD5 only against
  variants of the same size.
- ureq's `rustls` feature pulls aws-lc and webpki-roots (CDLA licence); use `rustls-no-provider` + ring + platform
  verifier.
