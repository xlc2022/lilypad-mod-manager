using System.Collections.Immutable;
using DynamicData.Kernel;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Backend.Games.Locators;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.NexusModsApi;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// Steam games are found by the Rust library. These tests build a Steam installation on disk and check the games,
/// depots, Proton prefixes and launch options it finds.
/// </summary>
public sealed class NativeSteamLocatorTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<NativeSteamLocatorTests>(helper), IDisposable
{
    private const uint CyberpunkAppId = 1091500;
    private const ulong Owner = 76561197960287930UL;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("lilypad-steam-");

    public void Dispose() => _root.Delete(recursive: true);

    /// <summary>
    /// A file system whose home and program files folders are inside the test folder, so the locator finds the fake
    /// Steam installation at its default location.
    /// </summary>
    private (IFileSystem FileSystem, AbsolutePath Steam) FakeSteam()
    {
        var real = NexusMods.Paths.FileSystem.Shared;
        var root = real.FromUnsanitizedFullPath(_root.FullName);
        var home = root.Combine("home");
        var programFiles = root.Combine("programs");
        home.CreateDirectory();
        programFiles.CreateDirectory();
        var fileSystem = real.CreateOverlayFileSystem(
            new Dictionary<AbsolutePath, AbsolutePath>(),
            new Dictionary<KnownPath, AbsolutePath>
            {
                { KnownPath.HomeDirectory, home },
                { KnownPath.XDG_DATA_HOME, home.Combine(".local/share") },
                { KnownPath.XDG_CONFIG_HOME, home.Combine(".config") },
                { KnownPath.ProgramFilesX86Directory, programFiles },
                { KnownPath.ProgramFilesDirectory, programFiles },
            });

        // The first default location inside the test folder; never write anywhere else.
        var steam = GameFinder.StoreHandlers.Steam.Services.SteamLocationFinder.GetDefaultSteamInstallationPaths(fileSystem)
            .First(p => p.InFolder(root));
        return (fileSystem, steam);
    }

    private static void Write(AbsolutePath path, string text)
    {
        path.Parent.CreateDirectory();
        File.WriteAllText(path.ToString(), text);
    }

    private static string Escape(AbsolutePath path) => path.ToString().Replace("\\", "\\\\");

    private SteamLocator Locator(IFileSystem fileSystem)
        => new(ServiceProvider.GetServices<IGameData>(), ServiceProvider.GetRequiredService<ILoggerFactory>(), fileSystem, registry: null);

    private static object Describe(GameLocatorResult result) => new
    {
        Game = result.Game.DisplayName,
        Path = result.Path.ToString(),
        LocatorIds = result.LocatorIds.Select(x => x.Value).ToArray(),
        result.Platform,
        result.StoreIdentifier,
        result.Store,
        Prefix = result.LinuxCompatabilityDataProvider?.WinePrefixDirectoryPath.ToString(),
    };

    [Fact]
    public async Task FindsGamesDepotsAndProtonPrefixes()
    {
        var (fileSystem, steam) = FakeSteam();
        var library = fileSystem.FromUnsanitizedFullPath(_root.FullName).Combine("library");
        Write(steam.Combine("config/libraryfolders.vdf"), $$"""
            "libraryfolders"
            {
            	"0" { "path" "{{Escape(steam)}}" "apps" { "10" "1" } }
            	"1" { "path" "{{Escape(library)}}" "apps" { "{{CyberpunkAppId}}" "1" } }
            }
            """);
        Write(steam.Combine("steamapps/appmanifest_10.acf"), """
            "AppState" { "appid" "10" "Universe" "1" "name" "Not a managed game" "StateFlags" "4" "installdir" "Ten" }
            """);
        Write(library.Combine($"steamapps/appmanifest_{CyberpunkAppId}.acf"), $$"""
            "AppState"
            {
            	"appid"		"{{CyberpunkAppId}}"
            	"Universe"		"1"
            	"name"		"Cyberpunk 2077"
            	"StateFlags"		"4"
            	"installdir"		"Cyberpunk 2077"
            	"LastOwner"		"{{Owner}}"
            	"buildid"		"20000000"
            	"InstalledDepots"
            	{
            		"1091501" { "manifest" "7442526744440893932" "size" "70000000000" }
            		"1091502" { "manifest" "18446744073709551615" "size" "5" }
            	}
            }
            """);
        library.Combine($"steamapps/compatdata/{CyberpunkAppId}/pfx/drive_c").CreateDirectory();
        Write(steam.Combine($"userdata/{Owner & 0xFFFFFFFF}/config/localconfig.vdf"), $$"""
            "UserLocalConfigStore"
            {
            	"Software" { "Valve" { "Steam" { "apps" { "{{CyberpunkAppId}}" { "LaunchOptions" "WINEDLLOVERRIDES=\"winmm,version=n,b\" %command%" } } } } }
            }
            """);

        var found = Locator(fileSystem).Locate().ToArray();

        var gameFolder = library.Combine("steamapps/common/Cyberpunk 2077");
        var prefix = library.Combine($"steamapps/compatdata/{CyberpunkAppId}/pfx");
        found.Select(Describe).Should().BeEquivalentTo(new[]
        {
            new
            {
                Game = "Cyberpunk 2077",
                Path = gameFolder.ToString(),
                LocatorIds = new[] { "7442526744440893932", "18446744073709551615" },
                Platform = System.Runtime.InteropServices.OSPlatform.Windows,
                StoreIdentifier = CyberpunkAppId.ToString(),
                Store = GameStore.Steam,
                Prefix = (string?)prefix.ToString(),
            },
        }, o => o.WithStrictOrdering());

        var overrides = (await found[0].LinuxCompatabilityDataProvider!.GetWineDllOverrides(CancellationToken.None))!.Value;
        overrides.Select(x => x.DllName).Should().Equal("winmm", "version");
        foreach (var dll in overrides)
            dll.OverrideTypes.Should().Equal(WineDllOverrideType.Native, WineDllOverrideType.BuiltIn);

        // Without a Proton prefix the game counts as a native one.
        Directory.Delete(library.Combine("steamapps/compatdata").ToString(), recursive: true);
        var withoutPrefix = Locator(fileSystem).Locate().ToArray();
        withoutPrefix.Should().ContainSingle();
        withoutPrefix[0].Path.Should().Be(gameFolder);
        withoutPrefix[0].Platform.Should().Be(OSInformation.Shared.Platform);
        withoutPrefix[0].LinuxCompatabilityDataProvider.Should().BeNull();
    }

    /// <summary>
    /// Steam keeps the Proton prefix when the user goes back to the Linux build of a game that has one.
    /// </summary>
    [Fact]
    public void LeftoverProtonPrefixDoesNotMakeALinuxBuildAWindowsOne()
    {
        const uint appId = GameWithTwoBuilds.AppId;
        var (fileSystem, steam) = FakeSteam();
        Write(steam.Combine("config/libraryfolders.vdf"), $$"""
            "libraryfolders" { "0" { "path" "{{Escape(steam)}}" } }
            """);
        Write(steam.Combine($"steamapps/appmanifest_{appId}.acf"), $$"""
            "AppState" { "appid" "{{appId}}" "name" "Two builds" "StateFlags" "4" "installdir" "Two builds" }
            """);
        steam.Combine($"steamapps/compatdata/{appId}/pfx").CreateDirectory();
        var locator = new SteamLocator([new GameWithTwoBuilds()], ServiceProvider.GetRequiredService<ILoggerFactory>(), fileSystem, registry: null);
        var folder = steam.Combine("steamapps/common/Two builds");

        Write(folder.Combine("Game.exe"), "");
        var windowsBuild = locator.Locate().Single();
        windowsBuild.Platform.Should().Be(System.Runtime.InteropServices.OSPlatform.Windows);
        windowsBuild.LinuxCompatabilityDataProvider.Should().NotBeNull();

        folder.Combine("Game.exe").Delete();
        Write(folder.Combine("Game"), "");
        var linuxBuild = locator.Locate().Single();
        linuxBuild.Platform.Should().Be(OSInformation.Shared.Platform);
        linuxBuild.LinuxCompatabilityDataProvider.Should().BeNull();
    }

    private class GameWithTwoBuilds : IGameData
    {
        public const uint AppId = 413150;

        public GameId GameId { get; } = GameId.From("two-builds");
        public StoreIdentifiers StoreIdentifiers => new(GameId) { SteamAppIds = [AppId] };
        public string DisplayName => "Two builds";
        public Optional<NexusModsGameId> NexusModsGameId => Optional<NexusModsGameId>.None;
        public IStreamFactory IconImage => throw new NotSupportedException();
        public IStreamFactory TileImage => throw new NotSupportedException();

        public ImmutableDictionary<LocationId, AbsolutePath> GetLocations(IFileSystem fileSystem, GameLocatorResult gameLocatorResult)
            => ImmutableDictionary<LocationId, AbsolutePath>.Empty.Add(LocationId.Game, gameLocatorResult.Path);

        public GamePath GetPrimaryFile(GameInstallation installation)
            => new(LocationId.Game, installation.LocatorResult.TargetOS.IsWindows ? "Game.exe" : "Game");
    }

    [Fact]
    public void NoSteamFindsNothing()
    {
        var (fileSystem, _) = FakeSteam();
        Locator(fileSystem).Locate().Should().BeEmpty();
    }
}
