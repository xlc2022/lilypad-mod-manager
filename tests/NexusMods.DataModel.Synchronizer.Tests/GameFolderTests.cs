using System.Runtime.InteropServices;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// Adding a game from a folder the user picks (<see cref="IGameFolderService"/>). The test framework already locates
/// one Cyberpunk 2077 (store "Unknown"), which stands in for the copy a store locator found.
/// </summary>
public class GameFolderTests : ACyberpunkIsolatedGameTest<GameFolderTests>
{
    private const string AppManifest = """
        "AppState"
        {
        	"appid"		"1091500"
        	"name"		"Cyberpunk 2077"
        	"installdir"		"Cyberpunk 2077"
        	"buildid"		"17134712"
        	"InstalledDepots"
        	{
        		"1091501"
        		{
        			"manifest"		"5524772468349393427"
        			"size"		"63512532480"
        		}
        		"1091503"
        		{
        			"manifest"		"1193044343483785853"
        			"size"		"12"
        		}
        	}
        }
        """;

    private readonly IGameFolderService _service;
    private readonly IGameRegistry _registry;
    private readonly AbsolutePath _root;

    public GameFolderTests(ITestOutputHelper helper) : base(helper)
    {
        _service = ServiceProvider.GetRequiredService<IGameFolderService>();
        _registry = ServiceProvider.GetRequiredService<IGameRegistry>();
        _root = TemporaryFileManager.CreateFolder().Path;
    }

    private static async Task WriteGame(AbsolutePath folder)
    {
        var exe = folder.Combine("bin/x64/Cyberpunk2077.exe");
        exe.Parent.CreateDirectory();
        await exe.WriteAllBytesAsync([(byte)'M', (byte)'Z', 0x90, 0x00, 0x03]);
    }

    private async Task<AbsolutePath> WritePlainGame(string name)
    {
        var folder = _root.Combine(name);
        await WriteGame(folder);
        return folder;
    }

    private async Task<AbsolutePath> WriteSteamGame()
    {
        var steamapps = _root.Combine("SteamLibrary/steamapps");
        var folder = steamapps.Combine("common/Cyberpunk 2077");
        await WriteGame(folder);
        await steamapps.Combine("appmanifest_1091500.acf").WriteAllTextAsync(AppManifest);
        return folder;
    }

    private GameFolderCandidate CheckSingle(AbsolutePath folder)
    {
        var check = _service.Check(folder);
        check.Exists.Should().BeTrue();
        return check.Candidates.Should().ContainSingle().Subject;
    }

    [Fact]
    public async Task FolderWithoutAGameHasNoCandidates()
    {
        var folder = _root.Combine("empty");
        folder.CreateDirectory();
        await folder.Combine("readme.txt").WriteAllTextAsync("nothing here");

        var check = _service.Check(folder);
        check.Exists.Should().BeTrue();
        check.Candidates.Should().BeEmpty();

        _service.Check(_root.Combine("missing")).Exists.Should().BeFalse();
    }

    [Fact]
    public async Task SteamLibraryFolderIsAddedAsASteamCopy()
    {
        var folder = await WriteSteamGame();
        var before = _registry.LocateGameInstallations();

        var candidate = CheckSingle(folder);
        candidate.Game.Should().BeOfType<Cyberpunk2077Game>();
        candidate.Path.Should().Be(folder);
        candidate.IsCheckedFolder.Should().BeTrue();
        candidate.Store.Should().Be(GameStore.Steam);
        candidate.CanAdd.Should().BeTrue();

        var installation = await _service.Add(candidate);
        installation.LocatorResult.Store.Should().Be(GameStore.Steam);
        installation.LocatorResult.StoreIdentifier.Should().Be("1091500");
        installation.LocatorResult.Path.Should().Be(folder);
        installation.LocatorResult.LocatorIds.Select(id => id.Value).Should().Equal("5524772468349393427", "1193044343483785853");
        installation.Locations[LocationId.Game].Path.Should().Be(folder);
        _service.IsAddedFolder(installation).Should().BeTrue();

        var after = _registry.LocateGameInstallations();
        after.Should().Contain(installation);
        after.Should().HaveCount(before.Length + 1);

        // the games that were there before are the same objects, not new ones that merely look the same
        foreach (var existing in before)
        {
            after.Any(x => ReferenceEquals(x, existing)).Should().BeTrue();
            _service.IsAddedFolder(existing).Should().BeFalse();
        }

        _service.GetAddedFolders().Should().ContainSingle().Which.Installation.Should().BeSameAs(installation);
    }

    [Fact]
    public async Task ProtonPrefixOfASteamLibraryFolderIsFoundOnLinux()
    {
        var folder = await WriteSteamGame();
        var prefix = folder.Parent.Parent.Combine("compatdata/1091500/pfx");
        prefix.CreateDirectory();

        var installation = await _service.Add(CheckSingle(folder));
        var compatibility = installation.LocatorResult.LinuxCompatabilityDataProvider;

        if (OSInformation.Shared.IsLinux)
        {
            compatibility.Should().NotBeNull();
            compatibility!.WinePrefixDirectoryPath.Should().Be(prefix);
            installation.LocatorResult.Platform.Should().Be(OSPlatform.Windows, "a game with a Proton prefix is the Windows build");
            (await compatibility.GetInstalledWinetricksComponents(CancellationToken.None)).Should().BeEmpty();
            (await compatibility.GetWineDllOverrides(CancellationToken.None)).HasValue.Should().BeFalse("they are in the launch options of a Steam installation the app doesn't know");
        }
        else
        {
            compatibility.Should().BeNull();
        }
    }

    [Fact]
    public async Task SteamUpdateIsPickedUpOnTheNextLocate()
    {
        var folder = await WriteSteamGame();
        await _service.Add(CheckSingle(folder));

        var manifest = folder.Parent.Parent.Combine("appmanifest_1091500.acf");
        await manifest.WriteAllTextAsync(AppManifest.Replace("5524772468349393427", "7777777777777777777"));
        _registry.ClearCache();

        var installation = _registry.LocateGameInstallations().Single(_service.IsAddedFolder);
        installation.LocatorResult.LocatorIds.Select(id => id.Value).Should().Equal("7777777777777777777", "1193044343483785853");
    }

    [Fact]
    public async Task FolderInsideOrAboveTheGameFindsTheGameFolder()
    {
        var folder = await WritePlainGame("Cyberpunk 2077");

        var inside = CheckSingle(folder.Combine("bin/x64"));
        inside.Path.Should().Be(folder);
        inside.IsCheckedFolder.Should().BeFalse();

        var above = CheckSingle(_root);
        above.Path.Should().Be(folder);
        above.IsCheckedFolder.Should().BeFalse();

        var installation = await _service.Add(inside);
        installation.LocatorResult.Path.Should().Be(folder);
    }

    [Fact]
    public async Task FolderWithoutStoreFilesIsAddedWithoutAStore()
    {
        var folder = await WritePlainGame("copy");

        var candidate = CheckSingle(folder);
        candidate.Store.Should().Be(GameStore.ManuallyAdded);

        var installation = await _service.Add(candidate);
        installation.LocatorResult.Store.Should().Be(GameStore.ManuallyAdded);
        installation.LocatorResult.LocatorIds.Should().BeEmpty();

        // no store ids, so the version is unknown and the app asks whether the folder is a fresh install
        (await LoadoutManager.IsGameVersionKnown(installation)).Should().BeFalse();
    }

    [Fact]
    public async Task SameFolderCanNotBeAddedTwice()
    {
        var folder = await WritePlainGame("copy");
        var candidate = CheckSingle(folder);
        await _service.Add(candidate);

        CheckSingle(folder).Existing.Should().NotBeNull();
        var act = async () => await _service.Add(candidate);
        (await act.Should().ThrowAsync<GameFolderException>()).WithMessage("*already in your games*");

        _service.GetAddedFolders().Should().ContainSingle();
    }

    [Fact]
    public async Task SecondCopyFromTheSameStoreIsRefused()
    {
        var first = await WritePlainGame("first");
        var second = await WritePlainGame("second");
        await _service.Add(CheckSingle(first));

        var candidate = CheckSingle(second);
        candidate.CanAdd.Should().BeFalse();
        candidate.Conflict!.LocatorResult.Path.Should().Be(first);

        var act = async () => await _service.Add(candidate);
        (await act.Should().ThrowAsync<GameFolderException>()).WithMessage("*only one copy*");
        _service.GetAddedFolders().Should().ContainSingle();
    }

    [Fact]
    public async Task FolderThatLostTheGameIsRefused()
    {
        var folder = await WritePlainGame("copy");
        var candidate = CheckSingle(folder);
        folder.Combine("bin/x64/Cyberpunk2077.exe").Delete();

        var act = async () => await _service.Add(candidate);
        await act.Should().ThrowAsync<GameFolderException>();
        _service.GetAddedFolders().Should().BeEmpty();
    }

    [Fact]
    public async Task ForgottenFolderIsNoLongerLocated()
    {
        var folder = await WritePlainGame("copy");
        var installation = await _service.Add(CheckSingle(folder));

        (await _service.Forget(_root.Combine("something else"))).Should().BeFalse();
        (await _service.Forget(folder)).Should().BeTrue();

        _registry.LocateGameInstallations().Should().NotContain(installation);
        _service.GetAddedFolders().Should().BeEmpty();
        folder.Combine("bin/x64/Cyberpunk2077.exe").FileExists.Should().BeTrue("forgetting a folder never touches the disk");

        // and it can be added again
        CheckSingle(folder).CanAdd.Should().BeTrue();
    }

    [Fact]
    public async Task ManagedFolderCanBeUsedAndIsNotForgotten()
    {
        var folder = await WritePlainGame("copy");
        var installation = await _service.Add(CheckSingle(folder));

        await LoadoutManager.RecordCurrentFilesAsGameFiles(installation);
        var loadout = await LoadoutManager.CreateLoadout(installation);
        loadout.InstallationInstance.Should().BeSameAs(installation);

        var act = async () => await _service.Forget(folder);
        (await act.Should().ThrowAsync<GameFolderException>()).WithMessage("*still managed*");
        _registry.LocateGameInstallations().Should().Contain(installation);
    }

    [Fact]
    public async Task MissingFolderIsSkippedButRemembered()
    {
        var folder = await WritePlainGame("copy");
        await _service.Add(CheckSingle(folder));

        folder.DeleteDirectory(recursive: true);
        _registry.ClearCache();

        _registry.LocateGameInstallations().Should().NotContain(x => _service.IsAddedFolder(x));
        var added = _service.GetAddedFolders().Should().ContainSingle().Subject;
        added.Path.Should().Be(folder);
        added.Installation.Should().BeNull();
    }
}
