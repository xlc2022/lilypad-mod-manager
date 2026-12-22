using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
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
/// Plugins.txt, which the app writes from the plugins of the game and its mods.
/// </summary>
public class PluginsFileTests(ITestOutputHelper outputHelper) : AIsolatedGameTest<PluginsFileTests, CreationEngine.SkyrimSE.SkyrimSE>(outputHelper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddCreationEngine()
            .AddAdapters()
            .AddUniversalGameLocator<CreationEngine.SkyrimSE.SkyrimSE>(new Version("1.6.1"))
            .AddSingleton<IFileSystem>(_ =>
            {
                // Plugins.txt and the saves are outside the game folder, in folders of the Windows user
                var shared = NexusMods.Paths.FileSystem.Shared;
                var home = shared.GetKnownPath(KnownPath.EntryDirectory) / $"{nameof(PluginsFileTests)}-{Guid.NewGuid()}";
                return shared.CreateOverlayFileSystem(new Dictionary<AbsolutePath, AbsolutePath>(), new Dictionary<KnownPath, AbsolutePath>
                {
                    { KnownPath.LocalApplicationDataDirectory, home / "AppData" },
                    { KnownPath.MyGamesDirectory, home / "My Games" },
                });
            })
            .AddSingleton(s =>
            {
                var fileSystem = s.GetRequiredService<IFileSystem>();
                return new TemporaryFileManager(fileSystem, fileSystem.GetKnownPath(KnownPath.EntryDirectory) / $"{nameof(PluginsFileTests)}-{Guid.NewGuid()}");
            });
    }

    private static readonly GamePath GamePlugin = new(LocationId.Game, "Data/Skyrim.esm");

    private AbsolutePath OnDisk(GamePath path) => GameInstallation.Locations.ToAbsolutePath(path);
    private AbsolutePath PluginsFile => OnDisk(new GamePath(LocationId.AppData, "Plugins.txt"));

    /// <summary>
    /// A plugin with only a header.
    /// </summary>
    private static byte[] Plugin(string author)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var name = Encoding.ASCII.GetBytes(author + "\0");

        writer.Write("TES4"u8);
        writer.Write(18 + 6 + name.Length);
        writer.Write(0); // flags
        writer.Write(0); // id
        writer.Write(0); // version control
        writer.Write((ushort)44);
        writer.Write((ushort)0);

        writer.Write("HEDR"u8);
        writer.Write((ushort)12);
        writer.Write(1.7f);
        writer.Write(0); // records
        writer.Write(0x800);

        writer.Write("CNAM"u8);
        writer.Write((ushort)name.Length);
        writer.Write(name);
        return stream.ToArray();
    }

    private async Task<LoadoutItemGroup.ReadOnly> InstallPlugin(Loadout.ReadOnly loadout, string name)
    {
        var plugin = Plugin(name);
        var hash = plugin.xxHash3();
        var size = Size.FromLong(plugin.Length);
        await FileStore.BackupFiles([new ArchivedFileEntry(new MemoryStreamFactory(name, new MemoryStream(plugin)), hash, size)]);

        var parent = LoadoutItemGroupId.From(loadout.MutableCollections().First().CollectionId);
        return await LoadoutManager.InstallItemWrapper(loadout, tx =>
        {
            var group = AddEmptyGroup(tx, loadout, name, parent);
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
            return Task.FromResult(group);
        });
    }

    private async Task<string[]> EnabledPlugins() => (await PluginsFile.ReadAllTextAsync())
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(static line => line.StartsWith('*'))
        .Select(static line => line[1..])
        .ToArray();

    private Task<bool> NeedsSync(Loadout.ReadOnly loadout)
    {
        loadout = loadout.Rebase();
        return Synchronizer.ShouldSynchronize(loadout, Synchronizer.GetLastScannedDiskState(loadout.Installation), Synchronizer.GetDiskStateForGame(loadout.Installation));
    }

    [Fact]
    public async Task EveryApplyUpdatesTheFile()
    {
        // The game's own plugin is only in the game folder, not in the file store
        OnDisk(GamePlugin).Parent.CreateDirectory();
        await OnDisk(GamePlugin).WriteAllBytesAsync(Plugin("Game"));

        var loadout = await CreateLoadout();
        await InstallPlugin(loadout, "First.esp");
        loadout = await Synchronizer.Synchronize(loadout.Rebase());
        (await EnabledPlugins()).Should().Equal("Skyrim.esm", "First.esp");
        (await NeedsSync(loadout)).Should().BeFalse("nothing changed since");

        var second = await InstallPlugin(loadout, "Second.esp");
        (await NeedsSync(loadout)).Should().BeTrue();
        loadout = await Synchronizer.Synchronize(loadout.Rebase());
        (await EnabledPlugins()).Should().BeEquivalentTo("Skyrim.esm", "First.esp", "Second.esp");

        // The game or its launcher wrote the file
        await PluginsFile.WriteAllTextAsync("*Skyrim.esm\n");
        await Synchronizer.ReindexState(GameInstallation);
        (await NeedsSync(loadout)).Should().BeTrue();
        await LoadoutManager.RemoveItems([second.LoadoutItemGroupId]);
        loadout = await Synchronizer.Synchronize(loadout.Rebase());
        (await EnabledPlugins()).Should().Equal("Skyrim.esm", "First.esp");
        (await NeedsSync(loadout)).Should().BeFalse();
    }
}
