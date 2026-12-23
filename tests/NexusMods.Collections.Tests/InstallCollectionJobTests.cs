using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Games.TestFramework;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;

namespace NexusMods.Collections.Tests;

public class InstallCollectionJobTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<InstallCollectionJobTests>(helper)
{
    // The second mod can't be installed: it wants to patch files of an archive, but its download isn't one
    private const string CollectionJson = """
    {
      "info": { "author": "curator", "authorUrl": "", "name": "Test", "description": "", "domainName": "cyberpunk2077" },
      "mods": [
        { "name": "Good mod", "version": "1", "optional": false, "domainName": "cyberpunk2077", "source": { "type": "bundle", "fileExpression": "good" } },
        { "name": "Broken mod", "version": "1", "optional": false, "domainName": "cyberpunk2077", "source": { "type": "browse", "url": "https://example.org/broken" }, "patches": { "a.txt": "00000000" } }
      ]
    }
    """;

    [Fact]
    public async Task AModThatFailsIsReportedAndTheOthersAreInstalled()
    {
        var (loadout, libraryFile, revision) = await CreateCollection();

        var task = InstallCollectionJob.Create(ServiceProvider, loadout, libraryFile, revision, revision.Downloads.ToArray());
        var group = await task;

        task.JobDefinition.Failures.Select(failure => failure.Name).Should().Equal("Broken mod");
        task.JobDefinition.Failures.Single().Reason.Should().NotBeNullOrWhiteSpace();

        var installed = group.AsCollectionGroup().AsLoadoutItemGroup().Children.Select(item => item.Name).ToArray();
        installed.Should().Equal("Good mod");
    }

    [Fact]
    public async Task InstallingAModTwiceAddsItOnce()
    {
        var (loadout, libraryFile, revision) = await CreateCollection();
        var group = await InstallCollectionJob.Create(ServiceProvider, loadout, libraryFile, revision, []);
        var download = revision.Downloads.Single(download => download.Name == "Good mod");

        // Both jobs are created before either has installed the mod, like a double click does
        var first = await InstallCollectionDownloadJob.Create(ServiceProvider, loadout, download, CancellationToken.None);
        var second = await InstallCollectionDownloadJob.Create(ServiceProvider, loadout, download, CancellationToken.None);

        var monitor = ServiceProvider.GetRequiredService<IJobMonitor>();
        var firstGroup = await monitor.Begin<InstallCollectionDownloadJob, LoadoutItemGroup.ReadOnly>(first);
        var secondGroup = await monitor.Begin<InstallCollectionDownloadJob, LoadoutItemGroup.ReadOnly>(second);

        secondGroup.Id.Should().Be(firstGroup.Id);
        LoadoutItemGroup.Load(Connection.Db, group.Id).Children.Should().ContainSingle();
    }

    private async Task<(Loadout.ReadOnly, NexusModsCollectionLibraryFile.ReadOnly, CollectionRevisionMetadata.ReadOnly)> CreateCollection()
    {
        var loadout = await CreateLoadout();

        await using var archivePath = await CreateTestArchive(new Dictionary<RelativePath, byte[]>
        {
            { "collection.json", Encoding.UTF8.GetBytes(CollectionJson) },
            { "bundled/good/archive/pc/mod/good.archive", "good"u8.ToArray() },
        });
        var archive = await RegisterLocalArchive(archivePath.Path);

        await using var brokenPath = await CreateTestFile("not an archive", new Extension(".txt"));
        var brokenFile = await LibraryService.AddLocalFile(brokenPath.Path);

        using var tx = Connection.BeginTransaction();

        tx.Add(archive.Id, NexusModsCollectionLibraryFile.CollectionSlug, CollectionSlug.From("abc123"));
        tx.Add(archive.Id, NexusModsCollectionLibraryFile.CollectionRevisionNumber, RevisionNumber.From(3));

        var user = tx.TempId();
        tx.Add(user, User.Name, "curator");
        tx.Add(user, User.NexusId, 42UL);

        var collection = tx.TempId();
        tx.Add(collection, CollectionMetadata.CollectionId, CollectionId.From(7));
        tx.Add(collection, CollectionMetadata.Slug, CollectionSlug.From("abc123"));
        tx.Add(collection, CollectionMetadata.Name, "Test");
        tx.Add(collection, CollectionMetadata.GameId, GameInstallation.Game.NexusModsGameId.Value);
        tx.Add(collection, CollectionMetadata.Author, user);

        var revision = tx.TempId();
        tx.Add(revision, CollectionRevisionMetadata.RevisionId, RevisionId.From(70));
        tx.Add(revision, CollectionRevisionMetadata.RevisionNumber, RevisionNumber.From(3));
        tx.Add(revision, CollectionRevisionMetadata.Collection, collection);

        var good = AddDownload(tx, revision, "Good mod", index: 0);
        tx.Add(good, CollectionDownloadBundled.BundledPath, (RelativePath)"good");

        var broken = AddDownload(tx, revision, "Broken mod", index: 1);
        tx.Add(broken, CollectionDownloadExternal.Md5, brokenFile.AsLibraryFile().Md5.Value);
        tx.Add(broken, CollectionDownloadExternal.Size, brokenFile.AsLibraryFile().Size);
        tx.Add(broken, CollectionDownloadExternal.Uri, new Uri("https://example.org/broken"));

        var result = await tx.Commit();
        return (
            loadout.Rebase(),
            NexusModsCollectionLibraryFile.Load(result.Db, archive.Id),
            CollectionRevisionMetadata.Load(result.Db, result[revision])
        );
    }

    private static EntityId AddDownload(ITransaction tx, EntityId revision, string name, int index)
    {
        var download = tx.TempId();
        tx.Add(download, CollectionDownload.CollectionRevision, revision);
        tx.Add(download, CollectionDownload.Name, name);
        tx.Add(download, CollectionDownload.IsOptional, false);
        tx.Add(download, CollectionDownload.ArrayIndex, index);
        return download;
    }
}
