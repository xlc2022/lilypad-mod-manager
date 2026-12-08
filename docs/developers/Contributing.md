# Contributing

The rules every change follows (branches, commits, pull requests, no fallbacks, Rust first for new logic) are in
[AGENTS.md](https://github.com/xlc2022/lilypad-mod-manager/blob/main/AGENTS.md). This page covers getting a working setup.

## Prerequisites

- The **.NET 11 SDK** (the version is pinned in `global.json`; any 11.0.x works).
- **Rust** through [rustup](https://rustup.rs/). The build runs `cargo` for the native library in `native/`, and
  rustup installs the toolchain pinned in `native/rust-toolchain.toml`.
- An IDE, for example [JetBrains Rider](https://www.jetbrains.com/rider/) with the
  [Avalonia plugin](https://plugins.jetbrains.com/plugin/14839-avaloniarider), or
  [Visual Studio](https://visualstudio.microsoft.com/downloads/) with the
  [Avalonia extension](https://marketplace.visualstudio.com/items?itemName=AvaloniaTeam.AvaloniaVS).

Lilypad runs on Windows and Linux. macOS is not a target.

## Building and running

```bash
git submodule update --init --depth 1 extern/SMAPI
dotnet build NexusMods.App.sln
dotnet run --project src/NexusMods.App/NexusMods.App.csproj
```

Tests use Microsoft.Testing.Platform. To run what CI runs:

```bash
dotnet test --solution NexusMods.App.sln --no-build --treenode-filter "/**[(RequiresNetworking!=True)&(FlakeyTest!=True)]"
```

## Debugging without a store copy of a game

Lilypad finds games installed through Steam, GOG and other stores by itself. A game in any other folder can be
added from the **My Games** page or from the command line, using the built app (`as-main` runs the command without a running app)
(`src/NexusMods.App/bin/Debug/net11.0`):

```bash
LilypadModManager as-main game check-folder -f "/path/to/game"   # shows which supported game the folder holds
LilypadModManager as-main game add-folder -f "/path/to/game"
LilypadModManager as-main game folders                           # lists folders added by hand
LilypadModManager as-main game forget-folder -f "/path/to/game"  # nothing on disk is touched
```

A copy that isn't installed properly may not start, but the rest of the app works with it.

## Tests that need a Nexus Mods API key

Tests that call the Nexus Mods API are tagged `RequiresNetworking` (some also `RequiresApiKey`) and need the
`NEXUS_API_KEY` environment variable. Create a key on your
[Nexus Mods API key page](https://www.nexusmods.com/users/myaccount?tab=api). CI does not run these tests.

## Translations

UI strings live in `.resx` files under `src/NexusMods.App.UI/Resources`; see
[Localization and Translation](./development-guidelines/LocalizationAndTranslation.md).

## For package maintainers

- Use `io.github.xlc2022.LilypadModManager` as the reverse-DNS id (Flatpak and similar). The Desktop Entry
  ([`io.github.xlc2022.LilypadModManager.desktop`](https://github.com/xlc2022/lilypad-mod-manager/blob/main/src/NexusMods.App/io.github.xlc2022.LilypadModManager.desktop))
  and the AppStream file
  ([`io.github.xlc2022.LilypadModManager.metainfo.xml`](https://github.com/xlc2022/lilypad-mod-manager/blob/main/src/NexusMods.App/io.github.xlc2022.LilypadModManager.metainfo.xml))
  are in `src/NexusMods.App`, with [`icon.svg`](https://github.com/xlc2022/lilypad-mod-manager/blob/main/src/NexusMods.App/icon.svg) and
  [`icon.ico`](https://github.com/xlc2022/lilypad-mod-manager/blob/main/src/NexusMods.App/icon.ico). In the Desktop Entry, replace `${INSTALL_EXEC}` with the
  absolute path to the `LilypadModManager` binary.
- Packages are built with [PupNet](https://github.com/kuiperzone/PupNet-Deploy), which runs `dotnet publish`
  first; see `.github/workflows/build-linux-pupnet.yaml` and the publish arguments in
  [`app.pupnet.conf`](https://github.com/xlc2022/lilypad-mod-manager/blob/main/src/NexusMods.App/app.pupnet.conf). Without PupNet, still prefer `dotnet publish` to
  `dotnet build`. Linux `linux-x64` publishes bundle their own ICU (see AGENTS.md).
- Compile constants (`-p:DefineConstants="NAME"`) are listed in [`Directory.Build.props`](https://github.com/xlc2022/lilypad-mod-manager/blob/main/Directory.Build.props).
  The two that matter most for packages:
    - `NEXUSMODS_APP_USE_SYSTEM_EXTRACTOR`: use the `7zz` on `PATH` instead of the bundled one. Many mods come as
      RAR archives, so that `7zz` must support RAR.
    - `INSTALLATION_METHOD_PACKAGE_MANAGER`: the app doesn't write its own `.desktop` file at runtime, and tells
      users to update through their package manager.
