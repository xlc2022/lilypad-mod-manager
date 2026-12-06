using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// The file hash database is no longer updated, so a store patch released after it was built isn't in it.
/// These tests cover a game whose store version the database doesn't know.
/// </summary>
public class UnknownGameVersionTests : ACyberpunkIsolatedGameTest<UnknownGameVersionTests>
{
    private static readonly GamePath[] StoreFiles =
    [
        new(LocationId.Game, "bin/x64/Cyberpunk2077.exe"),
        new(LocationId.Game, "archive/pc/content/basegame_1_engine.archive"),
        new(LocationId.Game, "engine/config/base/engine.ini"),
    ];

    public UnknownGameVersionTests(ITestOutputHelper helper) : base(helper)
    {
        // Runs before the game is located, so the installation reports a version the database doesn't know
        var locator = ServiceProvider.GetServices<IGameLocator>().OfType<UniversalStubbedGameLocator<Cyberpunk2077Game>>().Single();
        locator.LocatorIds = [StubbedFileHasherService.UnknownVersionLocatorId];
    }

    private async Task WriteStoreFiles()
    {
        foreach (var gamePath in StoreFiles)
        {
            var fullPath = GameInstallation.Locations.ToAbsolutePath(gamePath);
            fullPath.Parent.CreateDirectory();
            await fullPath.WriteAllTextAsync($"store content of {gamePath.Path}");
        }
    }

    private GamePath[] ExternalChanges(Loadout.ReadOnly loadout)
    {
        loadout = loadout.Rebase();
        return LoadoutOverridesGroup.FindByOverridesFor(loadout.Db, loadout.Id)
            .SelectMany(overrides => overrides.AsLoadoutItemGroup().Children)
            .OfTypeLoadoutItemWithTargetPath()
            .Select(item => (GamePath)item.TargetPath)
            .ToArray();
    }

    [Fact]
    public async Task VersionIsReportedAsUnknown()
    {
        (await LoadoutManager.IsGameVersionKnown(GameInstallation)).Should().BeFalse();
    }

    [Fact]
    public async Task ConfirmedFreshInstallHasNoExternalChanges()
    {
        await WriteStoreFiles();

        var recorded = await LoadoutManager.RecordCurrentFilesAsGameFiles(GameInstallation);
        recorded.Should().Be(StoreFiles.Length);

        var loadout = await CreateLoadout();
        ExternalChanges(loadout).Should().BeEmpty("the user confirmed these files came from the store");

        // The synchronizer sees them as game files, like files from the hash database
        var syncTree = await Synchronizer.BuildSyncTree(loadout.Rebase());
        foreach (var gamePath in StoreFiles)
            syncTree[gamePath].SourceItemType.Should().Be(LoadoutSourceItemType.Game);

        // A file the user adds later is still an external change
        var userFile = new GamePath(LocationId.Game, "bin/x64/plugins/userfile.dll");
        var userFileFullPath = GameInstallation.Locations.ToAbsolutePath(userFile);
        userFileFullPath.Parent.CreateDirectory();
        await userFileFullPath.WriteAllTextAsync("not from the store");

        loadout = await Synchronizer.Synchronize(loadout);
        ExternalChanges(loadout).Should().BeEquivalentTo([userFile]);
    }

    [Fact]
    public async Task StoppingManagementKeepsConfirmedGameFiles()
    {
        await WriteStoreFiles();
        await LoadoutManager.RecordCurrentFilesAsGameFiles(GameInstallation);
        var loadout = await CreateLoadout();

        var userFile = new GamePath(LocationId.Game, "bin/x64/plugins/userfile.dll");
        var userFileFullPath = GameInstallation.Locations.ToAbsolutePath(userFile);
        userFileFullPath.Parent.CreateDirectory();
        await userFileFullPath.WriteAllTextAsync("not from the store");
        await Synchronizer.Synchronize(loadout);

        await LoadoutManager.UnManage(GameInstallation, runGc: false, cleanGameFolder: true);

        foreach (var gamePath in StoreFiles)
            GameInstallation.Locations.ToAbsolutePath(gamePath).FileExists.Should().BeTrue($"{gamePath} is a confirmed game file");

        userFileFullPath.FileExists.Should().BeFalse("files added while the game was managed are removed when it stops being managed");
        LocalGameFile.All(Connection.Db).Should().BeEmpty("the confirmation is asked again if the game is managed again");
    }

    [Fact]
    public async Task StoppingManagementWithoutConfirmationDoesNotDeleteOriginalFiles()
    {
        // The user said they had added files, so nothing was recorded and everything is an external change
        await WriteStoreFiles();
        var loadout = await CreateLoadout();
        ExternalChanges(loadout).Should().BeEquivalentTo(StoreFiles);

        await LoadoutManager.UnManage(GameInstallation, runGc: false, cleanGameFolder: true);

        foreach (var gamePath in StoreFiles)
            GameInstallation.Locations.ToAbsolutePath(gamePath).FileExists.Should().BeTrue($"{gamePath} was in the folder before it was managed and may be a genuine game file");
    }
}
