using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Downloads;
using NexusMods.Abstractions.GC;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// The cleanup of the file store must not delete files that were just stored and whose records aren't saved yet.
/// </summary>
public class CleanupWhileStoringTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<CleanupWhileStoringTests>(helper)
{
    private IGarbageCollectorRunner Cleanup => ServiceProvider.GetRequiredService<IGarbageCollectorRunner>();

    /// <summary>
    /// A finished download that runs <paramref name="beforeSaving"/> after its files were stored and before the
    /// library item is saved.
    /// </summary>
    private class FinishedDownload(AbsolutePath file, Func<Task> beforeSaving) : IDownloadJob
    {
        public AbsolutePath Destination => file;
        public async ValueTask AddMetadata(ITransaction transaction, LibraryFile.New libraryFile) => await beforeSaving();
    }

    private async Task<LibraryFile.ReadOnly> Download(AbsolutePath file, Func<Task> beforeSaving)
    {
        var job = ServiceProvider.GetRequiredService<IJobMonitor>().Begin<IDownloadJob, AbsolutePath>(
            new FinishedDownload(file, beforeSaving),
            _ => ValueTask.FromResult(file)
        );
        return await LibraryService.AddDownload(job);
    }

    private static Dictionary<RelativePath, byte[]> ModFiles(string content) => new() { ["mod.txt"] = Encoding.UTF8.GetBytes(content) };

    [Fact]
    public async Task ApplyingWhileADownloadIsAddedKeepsItsFiles()
    {
        var loadout = await CreateLoadout();
        await using var archive = await CreateTestArchive(ModFiles("downloaded"));

        await Download(archive, async () => await SynchronizerService.Synchronize(loadout));

        (await FileStore.HaveFile("downloaded".xxHash3AsUtf8())).Should().BeTrue();
    }

    [Fact]
    public async Task CleaningUpWhileAModIsInstalledKeepsItsFiles()
    {
        var loadout = await CreateLoadout();
        const string content = "written by the installer";
        var bytes = Encoding.UTF8.GetBytes(content);

        await LoadoutManager.InstallItemWrapper(loadout, async tx =>
        {
            var group = AddEmptyGroup(tx, loadout, "Mod", LoadoutItemGroupId.From(loadout.MutableCollections().First().CollectionId));
            AddFile(tx, loadout, group, new GamePath(LocationId.Game, "bin/mod.txt"), content);

            using var stream = new MemoryStreamFactory("mod.txt", new MemoryStream(bytes));
            await FileStore.BackupFiles([new ArchivedFileEntry(stream, bytes.xxHash3(), Size.FromLong(bytes.Length))]);
            await Cleanup.RunAsync();
            return group;
        });

        (await FileStore.HaveFile(bytes.xxHash3())).Should().BeTrue();
    }

    [Fact]
    public async Task ALibraryFileThatIsNoArchiveSurvivesCleanup()
    {
        await using var file = await CreateTestFile("not an archive", new Extension(".archive"));
        await LibraryService.AddLocalFile(file);

        await Cleanup.RunAsync();

        (await FileStore.HaveFile("not an archive".xxHash3AsUtf8())).Should().BeTrue();
    }

    [Fact]
    public async Task ARequestedCleanupRunsOnceTheLastHolderIsDone()
    {
        var bytes = "unused"u8.ToArray();
        var first = await Cleanup.HoldOffAsync();
        var second = await Cleanup.HoldOffAsync();

        using var stream = new MemoryStreamFactory("unused.txt", new MemoryStream(bytes));
        await FileStore.BackupFiles([new ArchivedFileEntry(stream, bytes.xxHash3(), Size.FromLong(bytes.Length))]);
        await Cleanup.RunAsync();

        await first.DisposeAsync();
        await first.DisposeAsync();
        (await FileStore.HaveFile(bytes.xxHash3())).Should().BeTrue("the second holder isn't done");

        await second.DisposeAsync();
        (await FileStore.HaveFile(bytes.xxHash3())).Should().BeFalse("nothing uses the file");
    }

    [Fact]
    public async Task ManyCleanupsAndDownloadsAtOnceLoseNothing()
    {
        var hashes = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            await using var archive = await CreateTestArchive(ModFiles($"mod {i}"));
            await LibraryService.AddLocalFile(archive);
            await Cleanup.RunAsync();
            return $"mod {i}".xxHash3AsUtf8();
        })));

        foreach (var hash in hashes) (await FileStore.HaveFile(hash)).Should().BeTrue();
    }
}
