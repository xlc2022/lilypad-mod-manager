using System.Collections.Immutable;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Backend.Games.Locators;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// Steam games are found by the Rust library. These tests build a Steam installation on disk and check that it finds
/// the same games, depots and Proton prefixes as GameFinder, which it replaces.
/// </summary>
public sealed class NativeSteamLocatorTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<NativeSteamLocatorTests>(helper), IDisposable
{
    private const uint CyberpunkAppId = 1091500;
    private const ulong Owner = 76561197960287930UL;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("lilypad-steam-");

    public void Dispose() => _root.Delete(recursive: true);

    /// <summary>
    /// A file system whose home and program files folders are inside the test folder, so both GameFinder and the
    /// native code find the fake Steam installation at its default location.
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

    private SteamLocator Locator(IFileSystem fileSystem, bool native)
        => new(ServiceProvider.GetServices<IGameData>(), ServiceProvider.GetRequiredService<ILoggerFactory>(), fileSystem, registry: null, useNative: native);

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
    public void TheAppUsesTheRustCodeByDefault()
    {
        // The app's file system comes from AddFileSystem(), which is a FileSystem but not FileSystem.Shared.
        var locator = new SteamLocator(ServiceProvider.GetServices<IGameData>(), ServiceProvider.GetRequiredService<ILoggerFactory>(), ServiceProvider.GetRequiredService<IFileSystem>(), registry: null);
        locator.UsesNative.Should().BeTrue();
    }

    [Fact]
    public async Task FindsTheSameGamesAsGameFinder()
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

        var managed = Locator(fileSystem, native: false).LocateManaged().ToArray();
        var native = Locator(fileSystem, native: true).LocateNative();

        native.Should().NotBeNull();
        managed.Should().ContainSingle();
        native!.Select(Describe).Should().BeEquivalentTo(managed.Select(Describe), o => o.WithStrictOrdering());
        native[0].LocatorIds.Select(x => x.Value).Should().Equal("7442526744440893932", "18446744073709551615");

        var nativeOverrides = await native[0].LinuxCompatabilityDataProvider!.GetWineDllOverrides(CancellationToken.None);
        var managedOverrides = await managed[0].LinuxCompatabilityDataProvider!.GetWineDllOverrides(CancellationToken.None);
        nativeOverrides.Should().NotBeEmpty();
        nativeOverrides.Should().BeEquivalentTo(managedOverrides);

        // Without a Proton prefix the game counts as a native one, the same for both.
        Directory.Delete(library.Combine("steamapps/compatdata").ToString(), recursive: true);
        var nativeWithoutPrefix = Locator(fileSystem, native: true).LocateNative()!;
        nativeWithoutPrefix.Select(Describe).Should().BeEquivalentTo(Locator(fileSystem, native: false).LocateManaged().Select(Describe));
        nativeWithoutPrefix[0].LinuxCompatabilityDataProvider.Should().BeNull();
    }

    [Fact]
    public void NoSteamFindsNothing()
    {
        var (fileSystem, _) = FakeSteam();
        Locator(fileSystem, native: true).LocateNative().Should().BeEmpty();
        Locator(fileSystem, native: false).LocateManaged().Should().BeEmpty();
    }
}
