using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Abstractions.Loadouts.Synchronizers.Rules;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.Settings;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// An apply that fails or is cut off must leave the game folder as it was, and must not be taken for something the user did.
/// </summary>
public class FailedApplyTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<FailedApplyTests>(helper)
{
    private static readonly GamePath GameFile = new(LocationId.Game, "engine/config/base/engine.ini");
    private static readonly GamePath ModFile = new(LocationId.Game, "r6/scripts/a.reds");

    private AbsolutePath OnDisk(GamePath path) => GameInstallation.Locations.ToAbsolutePath(path);

    private async Task Write(GamePath path, string text)
    {
        OnDisk(path).Parent.CreateDirectory();
        await OnDisk(path).WriteAllTextAsync(text);
    }

    private Task<LoadoutItemGroup.ReadOnly> Install(Loadout.ReadOnly loadout, params (GamePath Path, string Text)[] files)
    {
        var parent = LoadoutItemGroupId.From(loadout.MutableCollections().First().CollectionId);
        return LoadoutManager.InstallItemWrapper(loadout, async tx =>
        {
            var group = AddEmptyGroup(tx, loadout, "Mod", parent);
            foreach (var (path, text) in files)
            {
                AddFile(tx, loadout, group, path, text);
                var stream = new MemoryStreamFactory("mod", new MemoryStream(Encoding.UTF8.GetBytes(text)));
                await FileStore.BackupFiles([new ArchivedFileEntry(stream, text.xxHash3AsUtf8(), Size.FromLong(text.Length))]);
            }
            return group;
        });
    }

    private async Task<Loadout.ReadOnly> LoadoutWithGameFile()
    {
        await Write(GameFile, "original");
        await LoadoutManager.RecordCurrentFilesAsGameFiles(GameInstallation);
        return await Synchronizer.Synchronize(await CreateLoadout());
    }

    private int Overrides() => DeletedFile.All(Connection.Db).Count() + LoadoutFile.All(Connection.Db)
        .Count(file => LoadoutOverridesGroup.Load(Connection.Db, file.AsLoadoutItemWithTargetPath().AsLoadoutItem().ParentId).IsValid());

    [Fact]
    public async Task UndoingTheChangeThatFailedKeepsTheOriginalFiles()
    {
        var loadout = await LoadoutWithGameFile();

        // The second file can't be written: a folder with a file in it has its name
        var blocked = new GamePath(LocationId.Game, "r6/blocked");
        await Write(new GamePath(LocationId.Game, "r6/blocked/file.txt"), "in the way");
        loadout = await Synchronizer.Synchronize(loadout.Rebase());
        var overrides = Overrides();

        var mod = await Install(loadout, (GameFile, "modded"), (blocked, "blocked"));
        var apply = () => Synchronizer.Synchronize(loadout.Rebase());
        await apply.Should().ThrowAsync<Exception>().WithMessage("*r6/blocked*");
        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("original", "a failed apply changes nothing");

        await LoadoutManager.RemoveItems([mod.LoadoutItemGroupId]);
        await apply();
        await apply();

        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("original");
        Overrides().Should().Be(overrides, "the user changed nothing");
    }

    [Fact]
    public async Task UndoingAChangeWhoseLoadOrderFileFailedKeepsTheOriginalFiles()
    {
        var loadout = await LoadoutWithGameFile();
        var mod = await Install(loadout, (ModFile, "script"));
        await Synchronizer.Synchronize(loadout.Rebase());

        // Removing the mod's file works, but writing a generated file after that doesn't
        await LoadoutManager.RemoveItems([mod.LoadoutItemGroupId]);
        var synchronizer = new SynchronizerWithBrokenFile(ServiceProvider);
        var syncTree = await synchronizer.BuildSyncTree(loadout.Rebase());
        syncTree[BrokenFile.FilePath] = new SyncNode { SourceItemType = LoadoutSourceItemType.Intrinsic, Actions = Actions.WriteIntrinsic };
        var apply = () => synchronizer.RunActions(syncTree, loadout.Rebase());
        await apply.Should().ThrowAsync<IOException>();
        OnDisk(ModFile).FileExists.Should().BeFalse();

        await Install(loadout.Rebase(), (ModFile, "script"));
        await Synchronizer.Synchronize(loadout.Rebase());
        (await OnDisk(ModFile).ReadAllTextAsync()).Should().Be("script");
        DeletedFile.All(Connection.Db).Should().BeEmpty("the user deleted nothing");
    }

    private class SynchronizerWithBrokenFile(IServiceProvider provider) : Cyberpunk2077Synchronizer(provider)
    {
        public override Dictionary<GamePath, IIntrinsicFile> IntrinsicFiles(Loadout.ReadOnly loadout) => new() { { BrokenFile.FilePath, new BrokenFile() } };
    }

    private class BrokenFile : IIntrinsicFile
    {
        public static readonly GamePath FilePath = new(LocationId.Game, "load order.txt");
        public GamePath Path => FilePath;
        public Task Write(Stream stream, Loadout.ReadOnly loadout, Dictionary<GamePath, SyncNode> syncTree) => throw new IOException("the file is in use");
        public Task Ingest(Stream stream, Loadout.ReadOnly loadout, Dictionary<GamePath, SyncNode> syncTree, ITransaction tx) => Task.CompletedTask;
    }

    [Fact]
    public async Task AnApplyThatWasCutOffIsUndoneBeforeTheNextScan()
    {
        var loadout = await LoadoutWithGameFile();
        await Install(loadout, (GameFile, "modded"), (ModFile, "script"));

        // What is there if the app is killed after it moved the old file aside and placed one of the two new files
        var kept = OnDisk(GameFile).Parent / ".lilypad-1-old";
        File.Move(OnDisk(GameFile).ToString(), kept.ToString());
        await Write(ModFile, "script");
        var staged = OnDisk(GameFile).Parent / ".lilypad-2-new";
        await staged.WriteAllTextAsync("modded");
        var journal = JsonSerializer.Serialize(new
        {
            roots = new[] { GameInstallation.Locations[LocationId.Game].Path.ToString() },
            old = new[] { new { path = OnDisk(GameFile).ToString(), kept = kept.ToString() } },
            @new = new[]
            {
                new { path = OnDisk(GameFile).ToString(), kept = staged.ToString() },
                new { path = OnDisk(ModFile).ToString(), kept = (OnDisk(GameFile).Parent / ".lilypad-3-new").ToString() },
            },
            folders = new[] { OnDisk(ModFile).Parent.ToString() },
        });
        var store = ServiceProvider.GetRequiredService<ISettingsManager>().Get<DataModelSettings>().ArchiveLocations[0].ToPath(FileSystem);
        var journalPath = store / "apply-5f0c9a52-0000-4000-8000-000000000000.journal";
        // Size and write time of the new files
        var stamps = $"[[6,0],[6,{OnDisk(ModFile).FileInfo.LastWriteTimeUtc.Ticks}]]";
        await journalPath.WriteAllTextAsync($"{journal}\nplacing {stamps}");

        await Synchronizer.ReindexState(GameInstallation);
        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("original");
        OnDisk(ModFile).FileExists.Should().BeFalse();
        journalPath.FileExists.Should().BeFalse();
        OnDisk(GameFile).Parent.EnumerateFiles().Should().ContainSingle();

        await Synchronizer.Synchronize(loadout.Rebase());
        (await OnDisk(GameFile).ReadAllTextAsync()).Should().Be("modded");
        (await OnDisk(ModFile).ReadAllTextAsync()).Should().Be("script");
        Overrides().Should().Be(0);
    }

    [Fact]
    public async Task AnEmptyFolderWithTheNameOfAModFileIsReplaced()
    {
        var loadout = await CreateLoadout();
        Directory.CreateDirectory(OnDisk(ModFile).ToString());
        await Install(loadout, (ModFile, "script"));
        await Synchronizer.Synchronize(loadout.Rebase());
        (await OnDisk(ModFile).ReadAllTextAsync()).Should().Be("script");
    }

    [Fact]
    public async Task NothingIsWrittenOutsideTheGameFolder()
    {
        var loadout = await CreateLoadout();
        var outside = new GamePath(LocationId.Game, RelativePath.CreateUnsafe("../outside.txt"));
        await Install(loadout, (outside, "outside"));
        var apply = () => Synchronizer.Synchronize(loadout.Rebase());
        await apply.Should().ThrowAsync<Exception>().WithMessage("*../outside.txt*");
        (GameInstallation.Locations[LocationId.Game].Path.Parent / "outside.txt").FileExists.Should().BeFalse();
    }
}
