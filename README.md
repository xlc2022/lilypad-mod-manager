# Lilypad Mod Manager

Lilypad Mod Manager is a community fork of the [Nexus Mods app](https://github.com/Nexus-Mods/NexusMods.App),
which Nexus Mods stopped developing in January 2026. It is not made, endorsed or supported by Nexus Mods.

The fork focuses on large Cyberpunk 2077 setups that stay identical across Windows and Linux machines:

- Install and customize Nexus Mods collections.
- Export a whole setup to one file and import it on another machine (planned).
- Check that two machines built the same game folder before you load a save (planned).

## Differences from upstream

- **New name and separate data.** Lilypad stores its database, settings and logs in a `LilypadModManager` folder,
  so it never touches an existing Nexus Mods app install.
- **No telemetry.** Upstream usage tracking and diagnostics reporting to Nexus Mods are removed.
- **Updates come from this repository**, not from Nexus Mods releases.

## License

GPL-3.0, the same as upstream. See [LICENSE.md](LICENSE.md). Original code © Nexus Mods and contributors.
