using FluentAssertions;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Library;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers.Conflicts;
using NexusMods.Games.RedEngine.Cyberpunk2077.SortOrder;
using NexusMods.Games.TestFramework;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

public class LoadoutManagerTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<LoadoutManagerTests>(helper)
{
    private Task<LoadoutItemGroup.ReadOnly> InstallMod(Loadout.ReadOnly loadout, string name, string content)
    {
        var parent = LoadoutItemGroupId.From(loadout.MutableCollections().First().CollectionId);
        return LoadoutManager.InstallItemWrapper(loadout, tx =>
        {
            var group = AddEmptyGroup(tx, loadout, name, parent);
            AddFile(tx, loadout, group, new GamePath(LocationId.Game, "bin/shared.txt"), content);
            return Task.FromResult(group);
        });
    }

    private static string[] ModsByPriority(Loadout.ReadOnly loadout) => LoadoutItemGroupPriority
        .FindByLoadout(loadout.Db, loadout)
        .OrderBy(priority => priority.Priority)
        .Select(priority => priority.Target.AsLoadoutItem().Name)
        .ToArray();

    [Fact]
    public async Task InstallItemWrapperReturnsTheInstalledGroup()
    {
        var loadout = await CreateLoadout();
        var group = await InstallMod(loadout, "Mod A", "a");

        group.IsValid().Should().BeTrue();
        group.AsLoadoutItem().Name.Should().Be("Mod A");
        group.Children.Should().ContainSingle();
    }

    [Fact]
    public async Task CopyKeepsFileConflictChoices()
    {
        var loadout = await CreateLoadout();
        foreach (var name in new[] { "Mod A", "Mod B", "Mod C" }) await InstallMod(loadout, name, name);

        loadout = loadout.Rebase();
        var first = LoadoutItemGroupPriority.FindByLoadout(loadout.Db, loadout).OrderBy(x => x.Priority).First();
        await LoadoutManager.WinAllFileConflicts([first.LoadoutItemGroupPriorityId]);
        loadout = loadout.Rebase();
        ModsByPriority(loadout).Should().Equal("Mod B", "Mod C", "Mod A");

        var copy = await LoadoutManager.CopyLoadout(loadout);

        ModsByPriority(copy).Should().Equal("Mod B", "Mod C", "Mod A");
        ModsByPriority(loadout.Rebase()).Should().Equal("Mod B", "Mod C", "Mod A");
        LoadoutItemGroupPriority.FindByLoadout(copy.Db, copy)
            .Should().OnlyContain(priority => priority.Target.AsLoadoutItem().LoadoutId == copy.LoadoutId);
    }

    [Fact]
    public async Task CopyKeepsLoadOrders()
    {
        var loadout = await CreateLoadout();
        var collection = CollectionGroupId.From(loadout.MutableCollections().First().CollectionId);
        var variety = InitAndGetSortOrderManager().GetSortOrderVarieties().OfType<RedModSortOrderVariety>().Single();
        using (var tx = Connection.BeginTransaction())
        {
            foreach (var name in new[] { "alpha", "beta" })
            {
                var group = AddEmptyGroup(tx, loadout, name, LoadoutItemGroupId.From(collection));
                AddFile(tx, loadout, group, new GamePath(LocationId.Game, $"mods/{name}/info.json"));
            }
            await tx.Commit();
        }

        var order = (await variety.GetOrCreateSortOrderFor(loadout, loadout.LoadoutId)).Value;
        await variety.ReconcileSortOrder(order);
        var before = variety.GetRedModOrder(loadout, default);
        before.Should().HaveCount(2);
        await variety.MoveItemDelta(order, new SortItemKey<string>(before[0]), +1);
        variety.GetRedModOrder(loadout, default).Should().Equal(before[1], before[0]);

        var copy = await LoadoutManager.CopyLoadout(loadout);

        variety.GetRedModOrder(copy, default).Should().Equal(before[1], before[0]);
        variety.GetSortOrderIdFor(copy.LoadoutId).Value.Should().NotBe(order);
        variety.GetSortOrderIdFor(loadout.LoadoutId).Value.Should().Be(order);
    }

    [Fact]
    public async Task ReplacingAModKeepsItsCollectionAndConflictOrder()
    {
        var loadout = await CreateLoadout();
        var archive = FileSystem.GetKnownPath(KnownPath.EntryDirectory) / "Resources" / "TestMod.zip";
        var oldItem = (await LibraryService.AddLocalFile(archive)).AsLibraryFile().AsLibraryItem();
        var newItem = (await LibraryService.AddLocalFile(archive)).AsLibraryFile().AsLibraryItem();
        var collection = await CreateCollection(loadout, "Second collection");

        await InstallMod(loadout, "Mod A", "a");
        await LoadoutManager.InstallItem(oldItem, loadout, parent: collection.AsLoadoutItemGroup().LoadoutItemGroupId);
        await InstallMod(loadout, "Mod B", "b");
        ModsByPriority(loadout.Rebase()).Should().Equal("Mod A", "TestMod.zip", "Mod B");

        await LibraryService.ReplaceLinkedItemsInAllLoadouts(oldItem, newItem, new ReplaceLibraryItemOptions { IgnoreReadOnlyCollections = true });

        LibraryService.LoadoutsWithLibraryItem(oldItem).Should().BeEmpty();
        var installed = LibraryService.LoadoutsWithLibraryItem(newItem).Should().ContainSingle().Which.linkedItem;
        installed.AsLoadoutItemGroup().AsLoadoutItem().ParentId.Value.Should().Be(collection.Id);
        ModsByPriority(loadout.Rebase()).Should().Equal("Mod A", "TestMod.zip", "Mod B");
    }
}
