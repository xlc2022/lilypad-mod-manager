using System.Text;
using FluentAssertions;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.TestFramework;
using NexusMods.HyperDuck;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// Mods that spell the same path with different upper and lower case have the same file.
/// </summary>
public class PathCasingTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<PathCasingTests>(helper)
{
    private async Task<LoadoutItemGroup.ReadOnly> InstallMod(Loadout.ReadOnly loadout, string name, params (string Path, string Content)[] files)
    {
        foreach (var (_, content) in files)
        {
            await FileStore.BackupFiles([new ArchivedFileEntry(
                new MemoryStreamFactory("file", new MemoryStream(Encoding.UTF8.GetBytes(content))), content.xxHash3AsUtf8(), Size.FromLong(content.Length))]);
        }

        var parent = LoadoutItemGroupId.From(loadout.MutableCollections().First().CollectionId);
        return await LoadoutManager.InstallItemWrapper(loadout, tx =>
        {
            var group = AddEmptyGroup(tx, loadout, name, parent);
            foreach (var (path, content) in files) AddFile(tx, loadout, group, new GamePath(LocationId.Game, path), content);
            return Task.FromResult(group);
        });
    }

    [Fact]
    public async Task HigherPriorityModWinsAndTheConflictIsListed()
    {
        const int count = 12;
        var loadout = await CreateLoadout();
        var low = await InstallMod(loadout, "Low", Enumerable.Range(0, count).Select(i => ($"r6/scripts/mod{i}/file.reds", $"low {i}")).ToArray());
        var high = await InstallMod(loadout, "High", Enumerable.Range(0, count).Select(i => ($"r6/Scripts/Mod{i}/File.reds", $"high {i}")).ToArray());

        await Synchronizer.Synchronize(loadout.Rebase());

        var contents = Directory.EnumerateFiles((GameInstallation.Locations[LocationId.Game].Path / "r6").ToString(), "*.reds", SearchOption.AllDirectories)
            .Select(File.ReadAllText)
            .ToArray();
        contents.Should().BeEquivalentTo(Enumerable.Range(0, count).Select(i => $"high {i}"));

        Connection.Query<long>($"SELECT count(*) FROM synchronizer.ConflictingPaths({Connection})").Single().Should().Be(count);
        FileCounts("WinningFiles").Should().BeEquivalentTo([(low.Id, 0L), (high.Id, (long)count)]);
        FileCounts("LosingFiles").Should().BeEquivalentTo([(low.Id, (long)count), (high.Id, 0L)]);
    }

    private (EntityId, long)[] FileCounts(string column) => (column == "WinningFiles"
            ? Connection.Query<(EntityId, long)>($"SELECT Target, len(WinningFiles)::BIGINT FROM synchronizer.PriorityGroups({Connection})")
            : Connection.Query<(EntityId, long)>($"SELECT Target, len(LosingFiles)::BIGINT FROM synchronizer.PriorityGroups({Connection})"))
        .ToArray();

    [Fact]
    public async Task FileThatOneModHasTwiceIsNotAConflict()
    {
        var loadout = await CreateLoadout();
        await InstallMod(loadout, "Mod", ("r6/scripts/a.reds", "first"), ("r6/Scripts/A.reds", "second"));
        await Synchronizer.Synchronize(loadout.Rebase());

        Connection.Query<long>($"SELECT count(*) FROM synchronizer.ConflictingPaths({Connection})").Single().Should().Be(0);
        Connection.Query<long>($"SELECT count(*) FROM synchronizer.WinningFiles({Connection})").Single().Should().Be(1);
        var file = Directory.EnumerateFiles((GameInstallation.Locations[LocationId.Game].Path / "r6").ToString(), "*.reds", SearchOption.AllDirectories).Single();
        (await File.ReadAllTextAsync(file)).Should().Be("second", "it was added last");
    }

    [Theory]
    [InlineData("R6/Scripts/A.reds", "r6/scripts/a.reds")]
    [InlineData("ÄÖ/É.txt", "äö/é.txt")]
    [InlineData("日本/Ω.TXT", "日本/ω.txt")]
    public void PathKeyMatchesGamePath(string first, string second)
    {
        var sameKey = Connection.Query<bool>($"SELECT path_key({first}) = path_key({second})").Single();
        sameKey.Should().Be(new GamePath(LocationId.Game, first) == new GamePath(LocationId.Game, second));
        Connection.Query<bool>($"SELECT path_key({first}) = path_key({"other"})").Single().Should().BeFalse();
    }
}
