using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Abstractions.Loadouts.Synchronizers.Conflicts;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Backend;
using NexusMods.CrossPlatform;
using NexusMods.Games.Generic;
using NexusMods.Games.RedEngine;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.StardewValley;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.Collections.Tests;

public class InstallCollectionTests(ITestOutputHelper helper) : ACollectionInstallTest<InstallCollectionTests, Cyberpunk2077Game>(helper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddOSInterop()
            .AddRuntimeDependencies()
            .AddGenericGameSupport()
            .AddUniversalGameLocator<Cyberpunk2077Game>(new Version("1.61"))
            .AddRedEngineGames();
    }

    /// <summary>
    /// Names of the collection's mods, first in the order first.
    /// </summary>
    private string[] ModOrder(LoadoutId loadout)
    {
        var collection = CollectionIn(loadout);
        return LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout)
            .Where(x => x.Target.AsLoadoutItem().ParentId.Value == collection.Id)
            .OrderBy(x => x.Priority)
            .Select(x => x.Target.AsLoadoutItem().Name)
            .ToArray();
    }

    [Fact]
    public async Task OrderRulesThatContradictEachOtherAreLeftOutAndReported()
    {
        var loadout = await CreateLoadout();
        var collection = await AddCollection(
            [OneFile("0", "r6/0.txt"), OneFile("1", "r6/1.txt"), OneFile("2", "r6/2.txt")],
            _ => [RuleByTag("after", 0, 1), RuleByTag("after", 1, 0), RuleByTag("before", 2, 1)]
        );

        var job = await Install(collection, loadout);

        job.OrderConflicts.Should().Equal(new CollectionOrderConflict("Mod 0", "Mod 1"));
        CollectionIn(loadout).IsDisabled.Should().BeFalse("contradicting order rules don't break the mods");
        ModOrder(loadout).Should().Equal("Mod 2", "Mod 1", "Mod 0");
    }

    [Fact]
    public async Task OneArchiveCanBeListedTwiceWithAnOrder()
    {
        // The rules name both mods by the checksum of the same archive; only the tags tell them apart.
        var loadout = await CreateLoadout();
        var collection = await AddCollection(
            [OneFile("same", "r6/0.txt"), OneFile("same", "r6/1.txt")],
            md5s =>
            [
                new
                {
                    type = "after",
                    source = new { fileMD5 = md5s[0], tag = TagOf(0) },
                    reference = new { fileMD5 = md5s[1], tag = TagOf(1) },
                },
            ]
        );
        collection.Md5s[0].Should().Be(collection.Md5s[1]);

        var job = await Install(collection, loadout);

        job.OrderConflicts.Should().BeEmpty();
        CollectionIn(loadout).IsDisabled.Should().BeFalse();
        ModOrder(loadout).Should().Equal("Mod 1", "Mod 0");
    }

    [Fact]
    public async Task ARuleFromAModToItselfIsIgnored()
    {
        var loadout = await CreateLoadout();
        var collection = await AddCollection([OneFile("0", "r6/0.txt")], _ => [RuleByTag("after", 0, 0)]);

        var job = await Install(collection, loadout);

        CollectionDownloadRules.All(Connection.Db).Should().BeEmpty();
        job.OrderConflicts.Should().BeEmpty();
        CollectionIn(loadout).IsDisabled.Should().BeFalse();
    }

    [Fact]
    public async Task InstallingAnOptionalModLeavesADisabledCollectionDisabled()
    {
        var loadout = await CreateLoadout();
        var collection = await AddCollection([OneFile("0", "r6/0.txt"), OneFile("1", "r6/1.txt", optional: true)]);

        await Install(collection, loadout);
        CollectionIn(loadout).IsDisabled.Should().BeFalse("a complete collection is switched on");

        await DisableItem(CollectionIn(loadout).Id);
        await Install(collection, loadout, 1);

        CollectionIn(loadout).IsDisabled.Should().BeTrue("the user switched the collection off");
        (await InstalledFiles(loadout)).Should().ContainKey(new GamePath(LocationId.Game, "r6/1.txt"));
    }

    [Fact]
    public async Task ACollectionIsSwitchedOnOnlyOnceItIsComplete()
    {
        var loadout = await CreateLoadout();
        var collection = await AddCollection([OneFile("0", "r6/0.txt"), OneFile("1", "r6/1.txt")]);

        await Install(collection, loadout, 0);
        CollectionIn(loadout).IsDisabled.Should().BeTrue();

        await Install(collection, loadout, 0, 1);
        CollectionIn(loadout).IsDisabled.Should().BeFalse();
    }

    [Fact]
    public async Task EveryCopyOfAPatchedFileIsPatched()
    {
        // The three files have the same contents, and the collection changes two of them.
        var loadout = await CreateLoadout();
        var collection = await AddCollection(
        [
            new TestMod(
                Files: new Dictionary<string, string>
                {
                    ["r6/scripts/a/mod.reds"] = "original",
                    ["r6/scripts/b/mod.reds"] = "original",
                    ["r6/scripts/c/mod.reds"] = "original",
                },
                Patches: new Dictionary<string, string>
                {
                    ["r6/scripts/a/mod.reds"] = "patched a",
                    ["r6/scripts/b/mod.reds"] = "patched b",
                }
            ),
        ]);

        await Install(collection, loadout);

        (await InstalledFiles(loadout)).Should().BeEquivalentTo(new Dictionary<GamePath, string>
        {
            [new GamePath(LocationId.Game, "r6/scripts/a/mod.reds")] = "patched a",
            [new GamePath(LocationId.Game, "r6/scripts/b/mod.reds")] = "patched b",
            [new GamePath(LocationId.Game, "r6/scripts/c/mod.reds")] = "original",
        });
    }

    [Fact]
    public async Task DeletingARevisionRemovesTheCollectionFromEveryLoadout()
    {
        var first = await CreateLoadout();
        var second = await CreateLoadout();
        var other = await CreateLoadout();
        var collection = await AddCollection([OneFile("0", "r6/0.txt")]);
        await Install(collection, first);
        await Install(collection, second);

        CollectionDownloader.GetLoadoutsWithRevision(collection.Revision, Connection.Db)
            .Select(x => x.LoadoutId).Should().BeEquivalentTo([first.LoadoutId, second.LoadoutId])
            .And.NotContain(other.LoadoutId);

        await ServiceProvider.GetRequiredService<CollectionDownloader>().DeleteRevision(collection.Revision);

        collection.Revision.Rebase(Connection.Db).IsValid().Should().BeFalse();
        NexusCollectionLoadoutGroup.All(Connection.Db).Should().BeEmpty();
        CollectionDownloader.GetLoadoutsWithRevision(collection.Revision, Connection.Db).Should().BeEmpty();
        (await InstalledFiles(first)).Should().BeEmpty();
        (await InstalledFiles(second)).Should().BeEmpty();
    }
}

/// <summary>
/// Collections for games whose mods go into a subfolder.
/// </summary>
public class InstallCollectionIntoModsFolderTests(ITestOutputHelper helper) : ACollectionInstallTest<InstallCollectionIntoModsFolderTests, StardewValley>(helper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddOSInterop()
            .AddRuntimeDependencies()
            .AddGenericGameSupport()
            .AddUniversalGameLocator<StardewValley>(new Version(1, 0), new Dictionary<RelativePath, byte[]> { ["Stardew Valley.deps.json"] = "{}"u8.ToArray() })
            .AddStardewValley();
    }

    [Fact]
    public async Task ReplicatedModsGoIntoTheModsFolder()
    {
        var loadout = await CreateLoadout();
        var collection = await AddCollection([OneFile("0", "SomeMod/manifest.json")]);

        await Install(collection, loadout);

        (await InstalledFiles(loadout)).Should().ContainKey(new GamePath(LocationId.Game, "Mods/SomeMod/manifest.json"))
            .And.NotContainKey(new GamePath(LocationId.Game, "SomeMod/manifest.json"));
    }
}
