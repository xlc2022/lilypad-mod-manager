# Frequently Asked Questions (FAQ)

This page includes answers to the commonly asked questions about the app. 

## Which games does the app support?
Lilypad supports the games the Nexus Mods app supported: Stardew Valley and Cyberpunk 2077 fully, and others
(such as Baldur's Gate 3 and Mount & Blade II: Bannerlord) after you turn on "Enable unsupported games" in
Settings. See [Games](../games/index.md). If your copy isn't found automatically, you can
[add it from a folder](../gettingstarted/AddGames.md#if-your-game-isnt-found).

## Is Lilypad made by Nexus Mods?
No. Lilypad is a community fork of the open-source Nexus Mods app, which Nexus Mods stopped developing in
January 2026. It isn't made, endorsed or supported by Nexus Mods, so report problems
[on GitHub](https://github.com/xlc2022/lilypad-mod-manager/issues/new/choose), not to Nexus Mods. It still uses the Nexus Mods website and your account for
downloads.

## How do I move my mod setup to another computer?
Export the loadout to a setup file and import it there. See [Setup Files](../features/SetupFiles.md).

## Why can't I log into the app or download from Nexus Mods?

These issues most often occur when your PC is not correctly handling Nexus Mods `nxm://` links. These links are used for communication between your web browser and the app. To reset the connection, see the [troubleshooting guide](./NexusModsDownloads.md).

## The game fails to start when I press Play
Lilypad shows "Game failed to start" when the game closes with code `0xC0000139`: a program file the game loads is
missing something it needs. Two causes are common:

- **A fresh install that was never started from its store.** Start the game once from Steam, GOG Galaxy or your
  other launcher, accept any license agreement it shows, then press Play in Lilypad again.
- **A mod's DLL file that doesn't match this game version**, often a script extender or plugin loader after a game
  patch. Update or disable mods that add DLL files, apply the loadout, and try again.

If neither helps, verify the game files in your store's launcher.

For any other code, Lilypad shows "Game closed with an error". The game may have started and crashed later, even
after hours of play. Check the [log files](./LogFiles.md).

## How do I find my log files?
To find your log files, please see [this guide](./LogFiles.md). 

## How can I move the location of my downloaded files?
To safely move your Library storage location, please follow [the guide here](./MoveLibraryLocation.md).
