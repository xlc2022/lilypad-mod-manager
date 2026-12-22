using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Games.CreationEngine.Abstractions;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.HyperDuck;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.Games.CreationEngine.Tests.SkyrimSE;

/// <summary>
/// The order of the plugins in Plugins.txt, and the folders the app manages.
/// </summary>
public class PluginOrderTests(ITestOutputHelper outputHelper) : AIsolatedGameTest<PluginOrderTests, CreationEngine.SkyrimSE.SkyrimSE>(outputHelper)
{
    [Flags]
    private enum PluginFlags { None = 0, Master = 0x1, Light = 0x200 }

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddCreationEngine()
            .AddAdapters()
            .AddUniversalGameLocator<CreationEngine.SkyrimSE.SkyrimSE>(new Version("1.6.1"));
    }

    /// <summary>
    /// A plugin with only a header.
    /// </summary>
    private static byte[] Plugin(PluginFlags flags, string[] masters)
    {
        using var fields = new MemoryStream();
        using var fieldWriter = new BinaryWriter(fields);
        fieldWriter.Write("HEDR"u8);
        fieldWriter.Write((ushort)12);
        fieldWriter.Write(1.7f);
        fieldWriter.Write(0); // records
        fieldWriter.Write(0x800);
        foreach (var master in masters)
        {
            var name = Encoding.ASCII.GetBytes(master + "\0");
            fieldWriter.Write("MAST"u8);
            fieldWriter.Write((ushort)name.Length);
            fieldWriter.Write(name);
            fieldWriter.Write("DATA"u8);
            fieldWriter.Write((ushort)8);
            fieldWriter.Write(0L);
        }

        using var plugin = new MemoryStream();
        using var writer = new BinaryWriter(plugin);
        writer.Write("TES4"u8);
        writer.Write((int)fields.Length);
        writer.Write((int)flags);
        writer.Write(0); // id
        writer.Write(0); // version control
        writer.Write((ushort)44);
        writer.Write((ushort)0);
        writer.Write(fields.ToArray());
        return plugin.ToArray();
    }

    private async Task<string[]> Order(params (string Name, PluginFlags Flags, string[] Masters)[] plugins)
    {
        var loadout = await CreateLoadout();
        using (var tx = Connection.BeginTransaction())
        {
            var group = AddEmptyGroup(tx, loadout, "Plugins");
            foreach (var (name, flags, masters) in plugins)
            {
                var plugin = Plugin(flags, masters);
                var hash = plugin.xxHash3();
                var size = Size.FromLong(plugin.Length);
                await FileStore.BackupFiles([new ArchivedFileEntry(new MemoryStreamFactory(name, new MemoryStream(plugin)), hash, size)]);
                _ = new LoadoutFile.New(tx, out var id)
                {
                    Hash = hash,
                    Size = size,
                    LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, id)
                    {
                        TargetPath = new GamePath(LocationId.Game, $"Data/{name}").ToGamePathParentTuple(loadout.Id),
                        LoadoutItem = new LoadoutItem.New(tx, id) { Name = name, LoadoutId = loadout.Id, ParentId = group },
                    },
                };
            }

            await tx.Commit();
        }

        loadout = loadout.Rebase();
        var syncTree = await Synchronizer.BuildSyncTree(loadout);
        var file = ((ALoadoutSynchronizer)Synchronizer).IntrinsicFiles(loadout)[((ICreationEngineGame)Game).PluginsFile];
        using var stream = new MemoryStream();
        await file.Write(stream, loadout, syncTree);
        return Encoding.UTF8.GetString(stream.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static line => line.StartsWith('*'))
            .Select(static line => line[1..])
            .ToArray();
    }

    [Fact]
    public async Task MastersComeFirstWhateverTheirExtension()
    {
        (await Order(
            ("A.esp", PluginFlags.None, []),
            ("B.esl", PluginFlags.Master | PluginFlags.Light, []),
            ("C.esm", PluginFlags.Master, []),
            ("D.esp", PluginFlags.Master, []) // a master with the wrong extension
        )).Should().SatisfyRespectively(
            first => first.Should().BeOneOf("C.esm", "D.esp"),
            second => second.Should().BeOneOf("C.esm", "D.esp"),
            third => third.Should().Be("B.esl"),
            fourth => fourth.Should().Be("A.esp"));
    }

    [Fact]
    public async Task ALightPatchForAnEspIsLoadedAfterIt()
    {
        (await Order(
            ("Patch.esl", PluginFlags.Master | PluginFlags.Light, ["Big.esp"]),
            ("Big.esp", PluginFlags.None, []),
            ("Main.esm", PluginFlags.Master, [])
        )).Should().Equal("Main.esm", "Big.esp", "Patch.esl");
    }

    [Fact]
    public async Task AMasterThatNeedsALightMasterIsLoadedAfterIt()
    {
        (await Order(
            ("Main.esm", PluginFlags.Master, ["Survival.esl"]),
            ("Survival.esl", PluginFlags.Master | PluginFlags.Light, [])
        )).Should().Equal("Survival.esl", "Main.esm");
    }

    [Fact]
    public async Task AWrapperFolderAroundAnArchiveIsRemoved()
    {
        var loadout = await CreateLoadout();
        await using var file = await CreateTestArchive(new Dictionary<RelativePath, byte[]>
        {
            { "My Textures/Textures.bsa", [1] },
            { "My Textures/Textures.ini", [2] },
        });
        var archive = await RegisterLocalArchive(file.Path);
        var result = await LoadoutManager.InstallItem(archive.AsLibraryFile().AsLibraryItem(), loadout);

        result.LoadoutItemGroup!.Value.Children.OfTypeLoadoutItemWithTargetPath()
            .Select(item => item.TargetPath.Item3.ToString())
            .Should().BeEquivalentTo("Data/Textures.bsa", "Data/Textures.ini");
    }

    [Fact]
    public void PluginsTxtGoesToTheFolderOfTheStoresVersion()
    {
        AbsolutePath AppData(GameStore store) => Game.GetLocations(FileSystem, new GameLocatorResult
        {
            Game = Game,
            Locator = GameInstallation.LocatorResult.Locator,
            LocatorIds = GameInstallation.LocatorResult.LocatorIds,
            Path = GameInstallation.LocatorResult.Path,
            StoreIdentifier = GameInstallation.LocatorResult.StoreIdentifier,
            Store = store,
        })[LocationId.AppData];

        AppData(GameStore.Steam).FileName.Should().Be("Skyrim Special Edition");
        AppData(GameStore.GOG).FileName.Should().Be("Skyrim Special Edition GOG");
    }

    [Fact]
    public void TheSavesAndSettingsAreNotManaged()
    {
        // Everything in a location is deleted together with the loadout or the game
        GameInstallation.Locations.Keys.Should().BeEquivalentTo([LocationId.Game, LocationId.AppData]);
    }
}
