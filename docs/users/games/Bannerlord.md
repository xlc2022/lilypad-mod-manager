# Mount & Blade II: Bannerlord

!!! example "Not fully supported"
    Bannerlord support is incomplete. Turn on "Enable unsupported games" in Settings (Experimental) to manage it, at your own risk. Report problems on [GitHub](https://github.com/xlc2022/lilypad-mod-manager/issues/new/choose).

## Features
In addition to basic mod management features, players also benefit from these dedicated features:

### Loadout Health Check
Get information on potential issues in your loadout(s). [Learn more about Health Checks.](../features/HealthCheck.md)

![An example Health Check message prompting the installation of a missing mod.](../images/0.7.2/HealthCheckExampleBannerlord.webp)

Diagnostics are shown in the following situations and uses the SubModule.xml file included with mods to generate these messages: 

- A mod is installed and requires another mod which is not installed or enabled.
- A mod is installed and requires a specific version of another mod which is not installed or enabled.
- Two mods are installed that are marked as incompatible or conflict with each other.
- The SubModule.xml file in the mod contains errors.
- The installed mods create a "circular dependency" meaning if you follow the dependencies for each mod you get into an infinite loop. 
- Load order items need attention. This could be that an entry should be loaded before or after another. 
- Bannerlord Software Extender is installed but the `BLSE.LoadingInterceptor` or `BLSE.AssemblyResolver` dependencies are missing.
- Bannerlord Software Extender is installed but Harmony is missing.


### Selective Game Backup
When managing Mount & Blade II: Bannerlord, the app will back up only the core game files (default) or the entire game folder. Backing up the whole game requires significantly more hard drive space. This option can be toggled in the :material-cog: Settings menu.

### Saves and settings
The save games and settings in `Documents/Mount and Blade II Bannerlord` are not part of a loadout. The app never moves or deletes them, not even when you remove the game.

### Modules
When started from the app, the game loads its own single player modules, the expansions you own and the enabled mods of the loadout. The optional Fast Mode module is left out; to play with it, start the game from its own launcher.

## Compatibility
This game can be managed via the app on the following operating systems and platforms. The application will automatically detect valid installations from supported game stores if possible. 

|| :fontawesome-brands-windows: Windows |  :fontawesome-brands-linux: Linux | :fontawesome-brands-apple: macOS |
|---|---|---|---|
| :fontawesome-brands-steam: [Steam](https://store.steampowered.com/app/261550/Mount__Blade_II_Bannerlord/) | :material-check-circle: | :material-check-circle: | :material-close-thick: |
| <img src="../../images/GOG.com_logo_white.svg" alt="GOG" width="14"/> [GOG](https://www.gog.com/en/game/mount_blade_ii_bannerlord) | :material-check-circle:[^1] | :material-close-thick: | :material-close-thick: |
| <img src="../../images/epic-games.svg" alt="Epic Games Store" width="14"/> [Epic Games Store](https://store.epicgames.com/en-US/p/mount-and-blade-2) | :material-close-thick:[^3] | :material-close-thick: | :material-close-thick: |
| :fontawesome-brands-xbox: [Xbox Game Pass (PC)](https://www.xbox.com/en-GB/games/store/mount-blade-ii-bannerlord/9pdhwz7x3p03) | :material-close-thick:[^2] | :material-close-thick: | :material-close-thick: |

[^1]: Offline backup installs from GOG.com cannot be detected automatically.
[^2]: Xbox Game Pass for PC is not yet supported.
[^3]: Epic Games Store is temporarily unsupported.
