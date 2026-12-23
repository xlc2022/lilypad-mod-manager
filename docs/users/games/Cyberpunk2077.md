Use Lilypad to manage your Cyberpunk 2077 mods!

## Features
In addition to basic mod management features, players also benefit from these dedicated features:

### Installed game version
The Cyberpunk card reads the patch number from your installed `Cyberpunk2077.exe`, including when you run it through
Proton on Linux. The number describes the executable on disk, not the latest update available from your store or the
version recorded in a loadout. If the card can’t read it, check that the executable from your intended patch is
present and intact. Lilypad won’t try to repair or update the game for you.

### Loadout Health Check
Get information on potential issues in your loadout(s). [Learn more about Health Checks.](../features/HealthCheck.md)

![An example Health Check message prompting the installation of a missing mod.](../images/0.11.1/HealthCheckExampleCyberpunk.webp)

Diagnostics are shown in the following situations: 

- A mod requires the REDmod DLC ([Steam](https://store.steampowered.com/app/2060310/Cyberpunk_2077_REDmod/)/[GOG](https://www.gog.com/game/cyberpunk_2077_redmod)/[Epic](https://store.epicgames.com/p/cyberpunk-2077)) but it is not installed. 
- A mod is installed and requires any of the following dependencies by they are not installed or enabled:
    - [Codeware](https://www.nexusmods.com/cyberpunk2077/mods/7780) - Detected by `.reds` files or Lua scripts with the `Codeware` global. 
    - [Virtual Atelier](https://www.nexusmods.com/cyberpunk2077/mods/2987) - Detected by `.reds` files uses hooks for this mod.
    - [Appearance Menu Mode](https://www.nexusmods.com/cyberpunk2077/mods/790) - Detected by Lua scripts in the `bin/x64/plugins/cyber_engine_tweaks/mods/AppearanceMenuMod/Collabs` folder.
    - [RED4Ext](https://www.nexusmods.com/cyberpunk2077/mods/2380) - Detected by `.dll` files in the `red4ext/plugins` folder.
    - [redscript](https://www.nexusmods.com/cyberpunk2077/mods/1511) - Detected by `.reds` files in the `r6` folder.
    - [TweakXL](https://www.nexusmods.com/cyberpunk2077/mods/4197) - Detected by `.tweak` files in the `r6/tweaks` folder.
    - [ArchiveXL](https://www.nexusmods.com/cyberpunk2077/mods/4198) - Detected by `.xl` files in the `archives` folder. 
    - [Cyber Engine Tweaks](https://www.nexusmods.com/cyberpunk2077/mods/107) - Detected by `.lua` files in the `bin/x64/plugins/cyber_engine_tweaks` folder. 
- When playing on Linux and any of the following issues are detected:
    - Protontricks is not installed (only shown when the REDmod DLC is installed and there are REDmods to deploy)
    - Winetricks packages are missing
    - WINE DLL overrides are not setup correctly

### REDmod Load Ordering
Some mods for Cyberpunk 2077 make use of the official REDmod format for loading content. The Load Order page allows users to decide on the order in which the game will load content from REDmods. By default, the mods at the **top** of the list will win if they have conflicting changes with another REDmod lower down in the order. 

![REDmod Load Order for Cyberpunk 2077.](../images/0.11.1/Cyberpunk2077LoadOrder.webp)

You can learn more about the REDmod format on [community wiki](https://wiki.redmodding.org/cyberpunk-2077-modding/for-mod-users/users-modding-cyberpunk-2077/redmod/usage).

When the last REDmod is disabled or removed, the next Apply empties `r6/cache/modded`, where REDmod puts its output, so the game
stops using it.

Changes in REDmods are always overwritten by similar changes inside archive mods.

### Archive load order from collections
When two `.archive` mods change the same game file, the one the game loads first wins. The game loads the archives
listed in `archive/pc/mod/modlist.txt` first, in that order, and then the rest alphabetically. When a collection
made with Vortex comes with its own archive order, Lilypad installs that `modlist.txt` with the collection, in a
"Load order" group inside it, exactly as Vortex writes it. Archives you add yourself load after the collection's.
Lilypad has no page for changing the archive order yet.

### Automated deployment for REDmods

??? info "REDmod with Heroic Launcher (Linux)"
    The app cannot run REDmod deployment automatically for users who have installed Cyberpunk 2077 through Heroic Launcher on Linux. To run REDmod in Heroic, ensure the "Enable Mods" checkbox is enabled under "Modify Installation". This will mean REDmods are deployed by Heroic Launcher before the game starts.
    ![The option to "Modify Installation" is under the options menu when viewing a game in Heroic Launcher](../images/0.6.1/REDmodHeroicModifyInstall.webp)
    ![The option to "Enable Mods" is under "REDmod Integration" in Heroic Launcher](../images/0.6.1/REDmodHeroicEnableMods.webp) 

When mods using the official REDmod system are installed, it may be necessary to run the the REDmod tool. The app will detect when this is necessary and run it automatically before starting the game. 

### Where mod files go
Lilypad places the files of every Cyberpunk 2077 mod you install the same way Vortex does, using the rules of
Vortex's Cyberpunk extension. Most Cyberpunk collections are built and tested with Vortex, and they list only which
mods to install, not where their files go, so following the same rules is what makes a collection work as its
curators intended. Mods that come with their own installer (FOMOD) use the choices you or the collection make. If
such an installer names files that are missing from the mod, the rest is installed and a notification lists what was
skipped.

- Files already in the game's folders (`archive`, `bin`, `r6`, `red4ext`, `engine`, `mods`) keep their paths, even
  when the mod wraps them in one extra folder.
- Loose `.archive` files go to `archive/pc/mod`. Loose redscript files and RED4ext plugins go into a folder named
  after the mod, read from the downloaded file's name.
- REDmods go to `mods/<name>`, where the name comes from the mod's `info.json` (dots become underscores).
- Readme and image files next to the game's folders go to `V2077/mod-extra-files/<mod name>`, so they don't clutter
  the game folder.
- A mod that fits none of the rules is copied into the game folder exactly as it is in its archive. Vortex would
  ask first; Lilypad doesn't, which is what collection curators tell Vortex users to choose.
- A few archives are refused, with Vortex's message: for example old tools Vortex no longer installs (CSVMerge,
  WolvenKit) and DLL mods that would overwrite files in `bin/x64`.

Empty folders that some mods ship are not created.

### Same setup on every computer
Lilypad is built around playing one Cyberpunk 2077 setup on several Windows and Linux computers. Export your
loadout to a [setup file](../features/SetupFiles.md), import it on the other computer, and use the check button
on the loadout card to confirm both game folders have the same files. Logs, caches and other files the game
writes while running are left out of that check.

Files the game and its frameworks rewrite every time you play are not tracked at all: logs, crash dumps,
`r6/cache/modded` (REDmod's deploy output and redscript's compiled scripts) and the backup of the game's scripts
that older redscript versions keep (`r6/cache/final.redscripts.bk`). They never show up in External Changes and
never go into a loadout or a setup file. A stale copy could otherwise come back after a game patch or on another
computer and stop the game from starting. They are rebuilt on the next launch.

### Game updates
When Steam or GOG updates the game to a version Lilypad doesn't know yet, it checks your files with the store
(see [Steam and GOG sign-in](../features/StoreSignIn.md)) instead of treating the new game files as mods.

### Selective Game Backup
When managing Cyberpunk 2077, the app will back up only the core game files (default) or the entire game folder. Backing up the whole game requires significantly more hard drive space. This option can be toggled in the :material-cog: Settings menu.

## Compatibility
This game can be managed via the app on the following operating systems and platforms. The application will automatically detect valid installations from supported game stores if possible. 

|| :fontawesome-brands-windows: Windows |  :fontawesome-brands-linux: Linux | :fontawesome-brands-apple: macOS |
|---|---|---|---|
| :fontawesome-brands-steam: [Steam](https://store.steampowered.com/app/1091500/Cyberpunk_2077/) | :material-check-circle: | :material-check-circle: | :material-close-thick: |
| <img src="../../images/GOG.com_logo_white.svg" alt="GOG" width="14"/> [GOG](https://www.gog.com/en/game/cyberpunk_2077) | :material-check-circle:[^1] | :material-check-circle:[^1][^2] | :material-close-thick: |
| <img src="../../images/epic-games.svg" alt="Epic Games Store" width="14"/> [Epic Games Store](https://store.epicgames.com/en-US/p/cyberpunk-2077) | :material-close-thick:[^3] | :material-close-thick: | :material-close-thick: |

[^1]: Offline backup installs from GOG.com cannot be detected automatically.
[^2]: [Heroic Launcher](https://heroicgameslauncher.com/) is required.  
[^3]: Epic Games Store is temporarily unsupported.
