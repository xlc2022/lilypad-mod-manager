using System.Reflection;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.DataModel.Undo;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.ProxyConsole;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

public class LoadoutVerbTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<LoadoutVerbTests>(helper)
{
    private static readonly GamePath ModFile = new(LocationId.Game, "r6/scripts/mod.reds");

    private sealed class NullRenderer : IRenderer
    {
        public ValueTask RenderAsync(IRenderable renderable) => ValueTask.CompletedTask;
        public ValueTask ClearAsync() => ValueTask.CompletedTask;
    }

    private Task<int> RunVerb(string name, Loadout.ReadOnly loadout, object value)
    {
        var verb = ServiceProvider.GetServices<VerbDefinition>().Single(verb => verb.Name == name);
        var arguments = verb.Info.GetParameters().Select(parameter =>
        {
            if (parameter.ParameterType == typeof(IRenderer)) return new NullRenderer();
            if (parameter.ParameterType == typeof(CancellationToken)) return CancellationToken.None;
            if (parameter.ParameterType == typeof(Loadout.ReadOnly)) return loadout.Rebase();
            return parameter.GetCustomAttribute<OptionAttribute>() is not null ? value : ServiceProvider.GetRequiredService(parameter.ParameterType);
        });
        return (Task<int>)verb.Info.Invoke(null, arguments.ToArray())!;
    }

    private Task Store(string content) => FileStore.BackupFiles([new ArchivedFileEntry(
            new MemoryStreamFactory("file", new MemoryStream(Encoding.UTF8.GetBytes(content))), content.xxHash3AsUtf8(), Size.FromLong(content.Length))]);

    private async Task<LoadoutItemGroup.ReadOnly> InstallMod(Loadout.ReadOnly loadout, string content)
    {
        await Store(content);
        var parent = LoadoutItemGroupId.From(loadout.MutableCollections().First().CollectionId);
        return await LoadoutManager.InstallItemWrapper(loadout, tx =>
        {
            var group = AddEmptyGroup(tx, loadout, content, parent);
            AddFile(tx, loadout, group, ModFile, content);
            return Task.FromResult(group);
        });
    }

    private string[] Mods(Loadout.ReadOnly loadout) => LoadoutItem.FindByLoadout(Connection.Db, loadout)
        .OfTypeLoadoutItemGroup()
        .Select(group => group.AsLoadoutItem().Name)
        .Where(name => name.StartsWith("mod "))
        .ToArray();

    [Fact]
    public async Task SettingTheSameVersionKeepsItAndItsIds()
    {
        var loadout = await CreateLoadout();
        var ids = loadout.LocatorIds.ToArray();
        ids.Should().NotBeEmpty();

        (await RunVerb("loadout version set", loadout, "1.0.Stubbed")).Should().Be(0);
        loadout = loadout.Rebase();
        loadout.LocatorIds.ToArray().Should().BeEquivalentTo(ids);
        loadout.GameVersion.Value.Should().Be("1.0.Stubbed");

        (await RunVerb("loadout version set", loadout, "1.1.Stubbed")).Should().Be(0);
        loadout = loadout.Rebase();
        loadout.LocatorIds.ToArray().Should().Equal(LocatorId.From("StubbedGameState_game_v2.zip"));
        loadout.GameVersion.Value.Should().Be("1.1.Stubbed");

        (await RunVerb("loadout version set", loadout, "9.9")).Should().NotBe(0);
        loadout.Rebase().GameVersion.Value.Should().Be("1.1.Stubbed");
    }

    [Fact]
    public async Task RevertRestoresTheModsOfARevision()
    {
        var loadout = await CreateLoadout();
        var other = await CreateLoadout();
        await InstallMod(other, "mod of the other loadout");
        var removedLater = await InstallMod(loadout, "mod removed later");

        // Applying is what makes a restore point
        await Synchronizer.Synchronize(loadout.Rebase());
        var undo = ServiceProvider.GetRequiredService<UndoService>();
        var revision = undo.RevisionsFor(loadout).Count - 1;

        await LoadoutManager.RemoveItems([removedLater.LoadoutItemGroupId]);
        await InstallMod(loadout, "mod added later");
        await InstallMod(other, "mod added to the other loadout later");
        await Synchronizer.Synchronize(loadout.Rebase());
        Mods(loadout).Should().BeEquivalentTo("mod added later");

        var diskEntries = DiskStateEntry.All(Connection.Db).Count();
        (await RunVerb("loadout revert", loadout, revision)).Should().Be(0);

        Mods(loadout).Should().BeEquivalentTo("mod removed later");
        Mods(other).Should().BeEquivalentTo("mod of the other loadout", "mod added to the other loadout later");
        DiskStateEntry.All(Connection.Db).Count().Should().Be(diskEntries, "what is on disk isn't part of the loadout");

        // The library still has the files of a removed mod
        await Store("mod removed later");
        await Synchronizer.Synchronize(loadout.Rebase());
        (await GameInstallation.Locations.ToAbsolutePath(ModFile).ReadAllTextAsync()).Should().Be("mod removed later");
    }

    [Fact]
    public async Task RevertToAnUnknownRevisionFails()
    {
        var loadout = await CreateLoadout();
        (await RunVerb("loadout revert", loadout, 1000)).Should().NotBe(0);
        (await RunVerb("loadout revert", loadout, -1)).Should().NotBe(0);
    }
}
