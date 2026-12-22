using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.GC;
using NexusMods.Abstractions.Library;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers.StubbedGames;

namespace NexusMods.DataModel.GarbageCollection.Tests.FindUsedFiles;

public class MarkUsedLibraryFilesTest(IServiceProvider serviceProvider, ILibraryService libraryService) : AGameTest<StubbedGame>(serviceProvider)
{
    [Fact]
    public async Task ShouldMarkAndUnmarkFilesCorrectly()
    {
        // Arrange
        var loadout = await CreateLoadout();
        var modFiles = new List<RelativePath>
        {
            "file-0", "file-1", "file-2",
            "file-3", "file-4", "file-5",
        };
        
        List<Hash> hashes;

        // Add files to the loadout
        LibraryArchive.ReadOnly libraryArchive;
        using (var tx = Connection.BeginTransaction())
        {
            libraryArchive = await CreateLibraryArchive(Connection, "FunNeverStopsAtTheNexus.zip");
            (_, hashes) = await AddModAsync(tx, modFiles, loadout, "Fun Never Stops at the Nexus", libraryArchive);
            await tx.Commit();
        }

        // Refresh the loadout to get the updated state
        Refresh(ref loadout);
        
        // Act
        var used = UsedFiles.Find(Connection.Db);

        // All files should be marked as used, and loadout items in use.
        for (var x = 0; x < modFiles.Count; x++)
            used.Contains(hashes[x]).Should().BeTrue($"File with hash {hashes[x]} should be marked as used");

        AssertAllLoadoutItemsAre(isUsed: true, reason: "LoadoutFile with hash {0} should be marked as used", used, loadout);

        // Delete the loadout
        // ReSharper disable once RedundantArgumentDefaultValue
        await DeleteLoadoutAsync(loadout.Id, GarbageCollectorRunMode.DoNotRun);
        
        // Do a GC run again, this time the loadout is deleted, however they still exist in library,
        // and thus should not be removed.
        used = UsedFiles.Find(Connection.Db);
        AssertAllLoadoutItemsAre(isUsed: true, reason: "The LibraryItem still exists; therefore, the. (File with Hash {} should still exist)", used, loadout);
        
        // Now delete the library item, and hopefully GC will clean up the rest.
        var libraryArchives = new[] { libraryArchive.AsLibraryFile().AsLibraryItem() };
        // ReSharper disable once RedundantArgumentDefaultValue
        await libraryService.RemoveLibraryItems(libraryArchives, GarbageCollectorRunMode.DoNotRun);
        
        used = UsedFiles.Find(Connection.Db);
        AssertAllLoadoutItemsAre(isUsed: false, reason: "LoadoutFile with hash {0} should not be marked as used after Loadout AND Library deletion.", used, loadout);
    }
    private static void AssertAllLoadoutItemsAre(bool isUsed, string reason, HashSet<Hash> used, Loadout.ReadOnly loadout)
    {
        // Verify that all LoadoutFiles in the loadout are marked as used
        foreach (var item in LoadoutItem.FindByLoadout(loadout.Db, loadout))
        {
            var hasTargetPath = item.TryGetAsLoadoutItemWithTargetPath(out var targetPath);
            var hasLoadoutFile = targetPath.TryGetAsLoadoutFile(out var loadoutFile);
            if (!hasTargetPath || !hasLoadoutFile)
                continue;
            
            used.Contains(loadoutFile.Hash).Should().Be(isUsed, reason, loadoutFile.Hash);
        }
    }

    public class Startup
    {
        // https://github.com/pengweiqhca/Xunit.DependencyInjection?tab=readme-ov-file#3-closest-startup
        // A trick for parallelizing tests with Xunit.DependencyInjection
        public void ConfigureServices(IServiceCollection services) => DIHelpers.ConfigureServices(services);
    }
}
