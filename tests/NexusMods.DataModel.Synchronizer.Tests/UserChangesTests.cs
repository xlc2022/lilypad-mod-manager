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
/// What the user does to files in the game folder between two syncs must never be undone or lost by a later sync.
/// </summary>
public class UserChangesTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<UserChangesTests>(helper)
{
    private static readonly GamePath ModFile = new(LocationId.Game, "bin/x64/ThisIsATestFile.txt");

    private AbsolutePath OnDisk(GamePath path) => GameInstallation.Locations.ToAbsolutePath(path);

    private async Task<Loadout.ReadOnly> LoadoutWithMod()
    {
        var loadout = await CreateLoadout();
        var archive = FileSystem.GetKnownPath(KnownPath.EntryDirectory) / "Resources" / "TestMod.zip";
        var libraryFile = await LibraryService.AddLocalFile(archive);
        await LoadoutManager.InstallItem(libraryFile.AsLibraryFile().AsLibraryItem(), loadout);
        loadout = await Synchronizer.Synchronize(loadout);
        OnDisk(ModFile).FileExists.Should().BeTrue();
        return loadout;
    }

    private static DeletedFile.ReadOnly[] DeletedFiles(Loadout.ReadOnly loadout) => LoadoutItem.FindByLoadout(loadout.Db, loadout)
        .OfTypeLoadoutItemWithTargetPath()
        .OfTypeDeletedFile()
        .ToArray();

    [Fact]
    public async Task FileAddedBackAfterDeletingItIsKept()
    {
        var loadout = await LoadoutWithMod();

        OnDisk(ModFile).Delete();
        loadout = await Synchronizer.Synchronize(loadout);
        DeletedFiles(loadout).Should().ContainSingle();

        await OnDisk(ModFile).WriteAllTextAsync("my own version");
        loadout = await Synchronizer.Synchronize(loadout);
        await Synchronizer.Synchronize(loadout);

        OnDisk(ModFile).FileExists.Should().BeTrue("the user put the file back");
        (await OnDisk(ModFile).ReadAllTextAsync()).Should().Be("my own version");
        DeletedFiles(loadout.Rebase()).Should().BeEmpty();
    }

    /// <summary>
    /// A game file whose original contents are in the file store (as after a mod replaced it), so a sync could put it back.
    /// </summary>
    private async Task<(GamePath, Loadout.ReadOnly)> LoadoutWithGameFile()
    {
        var gameFile = new GamePath(LocationId.Game, "engine/config/base/engine.ini");
        OnDisk(gameFile).Parent.CreateDirectory();
        await OnDisk(gameFile).WriteAllTextAsync("store version");
        await LoadoutManager.RecordCurrentFilesAsGameFiles(GameInstallation);
        await FileStore.BackupFiles([new ArchivedFileEntry(new NativeFileStreamFactory(OnDisk(gameFile)), "store version".xxHash3AsUtf8(), OnDisk(gameFile).FileInfo.Size)]);
        return (gameFile, await CreateLoadout());
    }

    [Fact]
    public async Task EditedGameFileStaysEdited()
    {
        var (gameFile, loadout) = await LoadoutWithGameFile();

        await OnDisk(gameFile).WriteAllTextAsync("edited by the user");
        loadout = await Synchronizer.Synchronize(loadout);
        LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemWithTargetPath()
            .Should().ContainSingle(item => item.TargetPath == gameFile, "it is an external change");
        await Synchronizer.Synchronize(loadout);

        (await OnDisk(gameFile).ReadAllTextAsync()).Should().Be("edited by the user");

        // Putting the original back (as Steam's file check does) ends the change
        await OnDisk(gameFile).WriteAllTextAsync("store version");
        loadout = await Synchronizer.Synchronize(loadout.Rebase());
        LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemWithTargetPath()
            .Should().NotContain(item => item.TargetPath == gameFile);
    }

    [Fact]
    public async Task DeletedGameFileStaysDeleted()
    {
        var (gameFile, loadout) = await LoadoutWithGameFile();

        OnDisk(gameFile).Delete();
        loadout = await Synchronizer.Synchronize(loadout);
        await Synchronizer.Synchronize(loadout);

        OnDisk(gameFile).FileExists.Should().BeFalse();
    }

    [Fact]
    public async Task EditedModFileStaysDeletedAfterDeletingIt()
    {
        var loadout = await LoadoutWithMod();
        await OnDisk(ModFile).WriteAllTextAsync("my own version");
        loadout = await Synchronizer.Synchronize(loadout);

        OnDisk(ModFile).Delete();
        loadout = await Synchronizer.Synchronize(loadout);
        await Synchronizer.Synchronize(loadout);

        OnDisk(ModFile).FileExists.Should().BeFalse("the user deleted it");
    }

    [Fact]
    public async Task FilesThatCantBeReadAreNotTreatedAsDeleted()
    {
        var loadout = await LoadoutWithMod();
        var folder = OnDisk(ModFile).Parent;

        // The folder is a link to a drive that isn't mounted
        var moved = folder.Parent.Parent.Parent / (Guid.NewGuid() + "_elsewhere");
        Directory.Move(folder.ToString(), moved.ToString());
        Directory.CreateSymbolicLink(folder.ToString(), (moved.Parent / "not_mounted").ToString());

        loadout = await Synchronizer.Synchronize(loadout);
        DeletedFiles(loadout).Should().BeEmpty("nobody deleted these files");

        // The drive is back
        if (OperatingSystem.IsWindows()) Directory.Delete(folder.ToString());
        else File.Delete(folder.ToString()); // a link to a missing folder counts as a file
        Directory.Move(moved.ToString(), folder.ToString());
        await Synchronizer.Synchronize(loadout);
        OnDisk(ModFile).FileExists.Should().BeTrue();
    }

    [Fact]
    public async Task MissingGameFolderIsNotTreatedAsDeletedFiles()
    {
        var loadout = await LoadoutWithMod();
        var folder = GameInstallation.Locations[LocationId.Game].Path;
        var moved = folder.Parent / (Guid.NewGuid() + "_elsewhere");
        Directory.Move(folder.ToString(), moved.ToString());

        var act = async () => await Synchronizer.Synchronize(loadout);
        await act.Should().ThrowAsync<DirectoryNotFoundException>();
        DeletedFiles(loadout.Rebase()).Should().BeEmpty();
        folder.DirectoryExists().Should().BeFalse("a sync must not build a new game folder where the game used to be");

        Directory.Move(moved.ToString(), folder.ToString());
        await Synchronizer.Synchronize(loadout);
        OnDisk(ModFile).FileExists.Should().BeTrue();
    }

    [Fact]
    public async Task FileWithOtherCasingIsRemovedWithItsMod()
    {
        var loadout = await LoadoutWithMod();
        var folder = OnDisk(ModFile).Parent;
        await (folder / "keeps the folder.txt").WriteAllTextAsync("");
        var renamed = OnDisk(ModFile).Parent.Combine("THISISATESTFILE.TXT");
        File.Move(OnDisk(ModFile).ToString(), renamed.ToString());
        loadout = await Synchronizer.Synchronize(loadout);

        var mod = LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemGroup().OfTypeLibraryLinkedLoadoutItem().Single();
        await DisableItem(mod.Id);
        await Synchronizer.Synchronize(loadout.Rebase());

        Directory.GetFiles(OnDisk(ModFile).Parent.ToString(), "*", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive })
            .Should().NotContain(file => file.EndsWith("ThisIsATestFile.txt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FoldersThatDifferOnlyInCasingBecomeOneFolder()
    {
        var loadout = await CreateLoadout();
        var parent = LoadoutItemGroupId.From(loadout.MutableCollections().First().CollectionId);
        using (var tx = Connection.BeginTransaction())
        {
            foreach (var path in new[] { "bin/x64/Plugins/a.txt", "bin/x64/plugins/b.txt" })
            {
                var group = AddEmptyGroup(tx, loadout, path, parent);
                AddFile(tx, loadout, group, new GamePath(LocationId.Game, path), path);
                await FileStore.BackupFiles([new ArchivedFileEntry(new MemoryStreamFactory(path, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(path))), path.xxHash3AsUtf8(), Size.FromLong(path.Length))]);
            }
            await tx.Commit();
        }

        await Synchronizer.Synchronize(loadout.Rebase());

        Directory.GetDirectories(OnDisk(new GamePath(LocationId.Game, "bin/x64")).ToString()).Should().ContainSingle();
    }
}
