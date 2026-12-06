# Add a game from a folder

- **Branch:** `claude/project-thread-3sktli` (agent tooling's name)
- **PR:** #25 (ready)
- **Status item:** Done table, "Add a game from a folder"
- **Last updated:** 2026-12-06

## Goal

The owner can point the app at a game folder that no store locator found (My Games page button and CLI). The app
works out which game it is and which store installed it, and treats it like a located game.

## Decisions

- Owner chose (2026-12-06) to build the real feature instead of removing upstream's obsolete `ManuallyAddedGame`
  hack, and to do the folder checks in Rust.
- Rust (`native/lilypad_core/src/game_folder.rs`) does the disk work: which game a folder holds, the game's top
  folder when the user picked a folder inside or above it, Windows or Linux build, and store details (Steam
  appmanifest through `steam::parse_app_manifest`, with depot manifest ids, last owner and Proton prefix; GOG
  `goggame-*.info`).
- The record (`GameFolder`) stores only the app's own game id and the path. Everything else is read from disk on
  every locate, so a Steam update is picked up.
- A folder in a Steam library is reported as a Steam copy (same store identifier and locator ids as the Steam
  locator), so version recognition, the Steam file check and launching through Steam work. Same for GOG.
- A folder that names no store is `GameStore.ManuallyAdded`: no version ids, so adding the game asks "fresh
  install?" (the flow from #15) and never offers "Clean folder".
- One installation per game and store (existing rule of `GameRegistry.TryGetMetadata`): a second copy from the same
  store is refused with a message, and an added folder is skipped when a store locator finds the same folder.
- No migration: the three old attributes are gone from the schema and two are new. No database can hold old
  records (nothing in the app wrote them), and the legacy-database tests open old databases fine.

## State

- Done and verified: Rust tests (`cargo test --release`), `NativeGameFolderTests`, `GameFolderTests` in
  `NexusMods.DataModel.Synchronizer.Tests` (12 tests), the projects around it (Native, SchemaVersions, CLI,
  Synchronizer, DataModel, Collections, UI, RedEngine, CrossPlatform, Backend). In the real app under Xvfb: CLI
  `game add-folder` on a fake Steam library, the card with the Steam icon, the forget button, and the folder
  chooser opening.
- Not verified: choosing a folder in the chooser and the message that follows (the GTK chooser couldn't be driven
  in the sandbox); Windows outside CI; a real Cyberpunk folder; launch options of an added Steam folder on Linux.

## Next steps

1. Owner: try "Add a game from a folder" on a real machine.
2. Possible follow-ups: Epic and Xbox details for added folders; a CLI test for the `game` verbs.

## Files and areas touched

`native/lilypad_core/src/{game_folder,vdf,lib}.rs`, `src/NexusMods.Native/Games`, `LilypadCore.cs`,
`NativeMethods.g.cs` (generated), `src/NexusMods.Sdk/Games` (`GameFolder`, `IGameFolderService`; `ManuallyAddedGame`
removed), `src/NexusMods.Backend/Games` (`GameFolderService`, `Locators/GameFolder*`, `GameRegistry`,
`SteamLocator` nested class made internal), `src/NexusMods.DataModel/CommandLine/Verbs/GameFolderVerbs.cs`,
`src/NexusMods.Games.FileHashes/FileHashesService.cs`, `src/NexusMods.App.UI` (My Games page, game card,
`AvaloniaInterop`). Hot files: `ServiceExtensions.cs` (Backend), `Services.cs` (DataModel), `Schema.verified.md`.

## Traps and open questions

- The file system from DI in `AIsolatedGameTest` is not `FileSystem.Shared`, so code that checks
  `ReferenceEquals(fileSystem, FileSystem.Shared)` takes its .NET path in those tests. The folder check uses
  `is FileSystem` and compares with what .NET sees instead.
- The CLI client prints nothing when its output is redirected in the sandbox (also for `loadouts list`); read the
  main process log instead.
- GTK's folder chooser under bare Xvfb can't be driven with xdotool reliably.
