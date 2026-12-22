using System.Text;
using FluentAssertions;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// Mods that contain files at paths the game writes to itself, which the scan of the game folder skips.
/// </summary>
public class FilteredModFilesTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<FilteredModFilesTests>(helper)
{
    private static readonly GamePath LogFile = new(LocationId.Game, "bin/x64/plugins/mod/install.log");
    private static readonly GamePath GameLog = new(LocationId.Game, "bin/x64/plugins/mod/game.log");

    private AbsolutePath OnDisk(GamePath path) => GameInstallation.Locations.ToAbsolutePath(path);

    private async Task<(Loadout.ReadOnly, LoadoutItemGroup.ReadOnly)> LoadoutWithMod()
    {
        const string content = "log of the mod";
        var loadout = await CreateLoadout();
        await FileStore.BackupFiles([new ArchivedFileEntry(
            new MemoryStreamFactory("file", new MemoryStream(Encoding.UTF8.GetBytes(content))), content.xxHash3AsUtf8(), Size.FromLong(content.Length))]);

        var parent = LoadoutItemGroupId.From(loadout.MutableCollections().First().CollectionId);
        var mod = await LoadoutManager.InstallItemWrapper(loadout, tx =>
        {
            var group = AddEmptyGroup(tx, loadout, "Mod", parent);
            AddFile(tx, loadout, group, LogFile, content);
            return Task.FromResult(group);
        });

        loadout = await Synchronizer.Synchronize(loadout.Rebase());
        OnDisk(LogFile).FileExists.Should().BeTrue();
        return (loadout, mod);
    }

    [Fact]
    public async Task FileIsNotTakenForDeletedAndGoesAwayWithTheMod()
    {
        var (loadout, mod) = await LoadoutWithMod();
        loadout = await Synchronizer.Synchronize(loadout);
        loadout = await Synchronizer.Synchronize(loadout);

        DeletedFile.All(Connection.Db).Should().BeEmpty("nobody deleted the file");
        OnDisk(LogFile).FileExists.Should().BeTrue();

        await LoadoutManager.RemoveItems([mod.LoadoutItemGroupId]);
        await Synchronizer.Synchronize(loadout.Rebase());
        OnDisk(LogFile).FileExists.Should().BeFalse("its mod was removed");
    }

    [Fact]
    public async Task FileTheGameWroteToIsLeftAlone()
    {
        var (loadout, mod) = await LoadoutWithMod();
        await OnDisk(LogFile).WriteAllTextAsync("log of the mod, and what the game added");
        await OnDisk(GameLog).WriteAllTextAsync("written by the game");
        loadout = await Synchronizer.Synchronize(loadout);

        DeletedFile.All(Connection.Db).Should().BeEmpty();
        (await OnDisk(LogFile).ReadAllTextAsync()).Should().EndWith("what the game added");

        await LoadoutManager.RemoveItems([mod.LoadoutItemGroupId]);
        await Synchronizer.Synchronize(loadout.Rebase());
        (await OnDisk(LogFile).ReadAllTextAsync()).Should().EndWith("what the game added");
        OnDisk(GameLog).FileExists.Should().BeTrue();
    }
}
