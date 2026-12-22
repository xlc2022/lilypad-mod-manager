using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.GC;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// The game's original files must survive mods that replace them, store updates and switching loadouts.
/// </summary>
public class OriginalGameFilesTests : ACyberpunkIsolatedGameTest<OriginalGameFilesTests>
{
    private static readonly GamePath GameFile = new(LocationId.Game, "engine/config/base/engine.ini");
    private static readonly GamePath NewGameFile = new(LocationId.Game, "engine/config/base/new.ini");

    private readonly UniversalStubbedGameLocator<Cyberpunk2077Game> _locator;

    public OriginalGameFilesTests(ITestOutputHelper helper) : base(helper)
    {
        _locator = ServiceProvider.GetServices<IGameLocator>().OfType<UniversalStubbedGameLocator<Cyberpunk2077Game>>().Single();
        _locator.LocatorIds = [StubbedFileHasherService.UnknownVersionLocatorId];
    }

    private AbsolutePath OnDisk(GamePath path) => GameInstallation.Locations.ToAbsolutePath(path);

    private async Task WriteToDisk(GamePath path, string content)
    {
        OnDisk(path).Parent.CreateDirectory();
        await OnDisk(path).WriteAllTextAsync(content);
    }

    private Task Store(string content) => FileStore.BackupFiles([new ArchivedFileEntry(
        new MemoryStreamFactory("file", new MemoryStream(Encoding.UTF8.GetBytes(content))),
        content.xxHash3AsUtf8(),
        Size.FromLong(Encoding.UTF8.GetByteCount(content)))]);

    private async Task<LoadoutItemGroup.ReadOnly> InstallMod(Loadout.ReadOnly loadout, GamePath path, string content)
    {
        await Store(content);
        var parent = LoadoutItemGroupId.From(loadout.MutableCollections().First().CollectionId);
        return await LoadoutManager.InstallItemWrapper(loadout, tx =>
        {
            var group = AddEmptyGroup(tx, loadout, "Mod", parent);
            AddFile(tx, loadout, group, path, content);
            return Task.FromResult(group);
        });
    }

    private async Task Disable(LoadoutItemGroup.ReadOnly mod)
    {
        using var tx = Connection.BeginTransaction();
        tx.Add(mod.Id, LoadoutItem.Disabled, Null.Instance);
        await tx.Commit();
    }

    [Fact]
    public async Task GameFileCanBeReadByItsHash()
    {
        await WriteToDisk(GameFile, "original");
        await CreateLoadout();
        await Synchronizer.ReindexState(GameInstallation);

        var source = new GameFileStreamSource(Connection, ServiceProvider);
        var hash = "original".xxHash3AsUtf8();

        source.Exists(hash).Should().BeTrue();
        await using var stream = await source.OpenAsync(hash);
        using var reader = new StreamReader(stream!);
        (await reader.ReadToEndAsync()).Should().Be("original");

        source.Exists("something else".xxHash3AsUtf8()).Should().BeFalse();
    }

    [Fact]
    public async Task OriginalThatAModAlsoContainedIsKept()
    {
        await WriteToDisk(GameFile, "original");
        await LoadoutManager.RecordCurrentFilesAsGameFiles(GameInstallation);
        var loadout = await CreateLoadout();

        // Stored for a mod in the library that has a copy of it
        await Store("original");

        var mod = await InstallMod(loadout, GameFile, "modded");
        await Synchronizer.Synchronize(loadout.Rebase());
        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("modded");

        // That mod is gone from the library, so nothing else uses the contents any more
        await ServiceProvider.GetRequiredService<IGarbageCollectorRunner>().RunAsync();
        (await FileStore.HaveFile("original".xxHash3AsUtf8())).Should().BeTrue();

        await Disable(mod);
        await Synchronizer.Synchronize(loadout.Rebase());
        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("original");
    }

    [Fact]
    public async Task ModFileIsNotTakenForTheOriginalAfterAStoreUpdate()
    {
        await WriteToDisk(GameFile, "original");
        await LoadoutManager.RecordCurrentFilesAsGameFiles(GameInstallation);
        var loadout = await CreateLoadout();
        var mod = await InstallMod(loadout, GameFile, "modded");
        await Synchronizer.Synchronize(loadout.Rebase());

        // An update that doesn't touch the file
        _locator.LocatorIds = [StubbedFileHasherService.UnknownUpdatedVersionLocatorId];
        await Synchronizer.Synchronize(loadout.Rebase());
        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("modded");

        await Disable(mod);
        await Synchronizer.Synchronize(loadout.Rebase());
        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("original");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstApplyAfterDeletingTheAppliedLoadoutPutsModFilesInPlace(bool originalFilesConfirmed)
    {
        await WriteToDisk(GameFile, "original");
        if (originalFilesConfirmed) await LoadoutManager.RecordCurrentFilesAsGameFiles(GameInstallation);
        var applied = await CreateLoadout();
        var other = await CreateLoadout();
        var mod = await InstallMod(other, GameFile, "modded");
        await LoadoutManager.DeleteLoadout(applied);
        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("original");

        await Synchronizer.Synchronize(other.Rebase());
        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("modded");

        if (!originalFilesConfirmed) return;
        await Disable(mod);
        await Synchronizer.Synchronize(other.Rebase());
        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("original");
    }

    [Fact]
    public async Task FirstApplyRemovesTheOriginalsTheLoadoutDeleted()
    {
        await WriteToDisk(GameFile, "original");
        await LoadoutManager.RecordCurrentFilesAsGameFiles(GameInstallation);
        var other = await CreateLoadout();
        await Synchronizer.Synchronize(other.Rebase());
        await Store("original");
        OnDisk(GameFile).Delete();
        await Synchronizer.Synchronize(other.Rebase());

        DeletedFile.All(Connection.Db).Should().ContainSingle();

        // Back to no applied loadout, with the original file in place
        await LoadoutManager.DeactivateCurrentLoadout(GameInstallation);
        await WriteToDisk(GameFile, "original");

        await Synchronizer.Synchronize(other.Rebase());
        OnDisk(GameFile).FileExists.Should().BeFalse();
        (await FileStore.HaveFile("original".xxHash3AsUtf8())).Should().BeTrue("it was backed up");
    }

    [Fact]
    public async Task FirstApplyKeepsFilesTheUserChanged()
    {
        await WriteToDisk(GameFile, "original");
        await LoadoutManager.RecordCurrentFilesAsGameFiles(GameInstallation);
        var applied = await CreateLoadout();
        var other = await CreateLoadout();
        await InstallMod(other, GameFile, "modded");
        await LoadoutManager.DeleteLoadout(applied);

        await WriteToDisk(GameFile, "edited by the user");
        await WriteToDisk(NewGameFile, "added by the user");
        await Synchronizer.Synchronize(other.Rebase());
        await Synchronizer.Synchronize(other.Rebase());

        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("edited by the user");
        (await OnDisk(NewGameFile).ReadAllTextAsync()).Should().Be("added by the user");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResetUsesTheVersionTheStoreInstalledWhileTheAppWasOpen(bool stopManaging)
    {
        _locator.LocatorIds = [LocatorId.From("StubbedGameState.zip")];
        InstallVersion("StubbedGameState.zip");
        var loadout = await CreateLoadout();

        // The store updates the game. The installation the app holds still names the old version.
        _locator.LocatorIds = [LocatorId.From("StubbedGameState_game_v2.zip")];
        InstallVersion("StubbedGameState_game_v2.zip");
        var updated = FilesOnDisk();

        if (stopManaging) await LoadoutManager.UnManage(GameInstallation, runGc: false);
        else await LoadoutManager.DeleteLoadout(loadout);

        FilesOnDisk().Should().BeEquivalentTo(updated);
    }

    private void InstallVersion(string archive)
    {
        using var zip = ZipFile.OpenRead((FileSystem.GetKnownPath(KnownPath.EntryDirectory) / "Resources" / archive).ToString());
        foreach (var entry in zip.Entries.Where(static entry => entry.FullName.StartsWith("game/") && entry.Length != 0))
        {
            var path = OnDisk(new GamePath(LocationId.Game, entry.FullName["game/".Length..]));
            path.Parent.CreateDirectory();
            entry.ExtractToFile(path.ToString(), overwrite: true);
        }
    }

    private (string, Hash)[] FilesOnDisk() => GameInstallation.Locations[LocationId.Game].Path.EnumerateFiles(recursive: true)
        .Select(file => (file.RelativeTo(GameInstallation.Locations[LocationId.Game].Path).ToString(), file.ReadAllBytesAsync().Result.xxHash3()))
        .ToArray();
}
