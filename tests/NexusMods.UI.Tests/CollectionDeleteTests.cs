using System.Reactive.Linq;
using DynamicData;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.App.UI.Helpers;
using NexusMods.App.UI.Pages;
using NexusMods.App.UI.Pages.LibraryPage;
using NexusMods.Collections;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using NexusMods.UI.Tests.Framework;

namespace NexusMods.UI.Tests;

public class CollectionDeleteTests(IServiceProvider provider) : AUiTest(provider)
{
    private static int _lastId;

    [Fact]
    public async Task DeletingARevisionNamesTheLoadoutsThatUseIt()
    {
        var revision = await AddRevision(installedIn: ["Zebra", "Apple"]);

        var message = CollectionDeleteHelpers.GetDeleteRevisionMessage(revision, Connection.Db);

        message.Should().Contain("revision 3 of 'Night City Essentials'");
        message.Should().EndWith("- Apple\n- Zebra");
        message.Should().NotContain("Unrelated");
    }

    [Fact]
    public async Task DeletingAnUnusedRevisionNamesNoLoadouts()
    {
        var revision = await AddRevision(installedIn: []);

        CollectionDeleteHelpers.GetDeleteRevisionMessage(revision, Connection.Db).Should().NotContain("loadouts");
    }

    [Fact]
    public async Task ARevisionCannotBeDeletedWhileItIsDownloaded()
    {
        var revision = await AddRevision(installedIn: []);
        var otherRevision = await AddRevision(installedIn: []);
        var jobMonitor = Provider.GetRequiredService<IJobMonitor>();

        bool? canDelete = null, canDeleteOther = null;
        using var subscription = CollectionDeleteHelpers.ObserveCanDeleteRevision(revision, jobMonitor).Subscribe(x => canDelete = x);
        using var otherSubscription = CollectionDeleteHelpers.ObserveCanDeleteRevision(otherRevision, jobMonitor).Subscribe(x => canDeleteOther = x);
        canDelete.Should().BeTrue();

        var release = new TaskCompletionSource<R3.Unit>();
        var job = jobMonitor.Begin<DownloadCollectionJob, R3.Unit>(new DownloadCollectionJob
        {
            Logger = null!,
            RevisionMetadata = revision,
            ItemType = CollectionDownloader.ItemType.Required,
            Downloader = null!,
            Db = Connection.Db,
            MaxDegreeOfParallelism = 1,
        }, async _ => await release.Task);

        await Eventually(() => canDelete.Should().BeFalse());
        canDeleteOther.Should().BeTrue();

        release.SetResult(R3.Unit.Default);
        await job;
        await Eventually(() => canDelete.Should().BeTrue());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilesThatAreNotFromNexusModsHaveADeleteEntry(bool madeByTheApp)
    {
        EntityId id;
        using (var tx = Connection.BeginTransaction())
        {
            id = tx.TempId();
            tx.Add(id, LibraryItem.Name, "Some file");
            tx.Add(id, LibraryFile.FileName, (RelativePath)"file.zip");
            tx.Add(id, LibraryFile.Hash, Hash.Zero);
            tx.Add(id, LibraryFile.Size, Size.One);
            if (madeByTheApp)
            {
                tx.Add(id, LibraryArchive.Archive, Null.Instance);
                tx.Add(id, ManuallyCreatedArchive.Source, ManuallyCreatedArchive.CreationSource.CollectionBundled);
            }
            else
            {
                tx.Add(id, LocalFile.OriginalPath, "file.zip");
            }

            id = (await tx.Commit())[id];
        }

        var filter = new LibraryFilter(LoadoutId.From(EntityId.From(1)), Provider.GetRequiredService<Cyberpunk2077Game>());
        var providers = Provider.GetServices<ILibraryDataProvider>().ToArray();
        ILibraryDataProvider dataProvider = madeByTheApp ? providers.OfType<ManuallyCreatedArchiveDataProvider>().Single() : providers.OfType<LocalFileDataProvider>().Single();

        using var items = dataProvider.ObserveLibraryItems(filter).AsObservableCache();
        await Eventually(() => items.Lookup(id).HasValue.Should().BeTrue());
        items.Lookup(id).Value.TryGet<LibraryComponents.DeleteItemAction>(LibraryColumns.Actions.DeleteItemComponentKey, out _).Should().BeTrue();
    }

    private async Task<CollectionRevisionMetadata.ReadOnly> AddRevision(string[] installedIn)
    {
        // The tests share a database, and ids from Nexus Mods are unique in it
        var id = (ulong)Interlocked.Increment(ref _lastId);

        var game = Provider.GetRequiredService<Cyberpunk2077Game>();
        await TestLoadouts.Create(Connection, game, GameStore.Unknown, name: "Unrelated");
        var loadouts = new List<Loadout.ReadOnly>();
        foreach (var name in installedIn) loadouts.Add(await TestLoadouts.Create(Connection, game, GameStore.Unknown, name: name));

        using var tx = Connection.BeginTransaction();
        var user = tx.TempId();
        tx.Add(user, User.Name, "curator");
        tx.Add(user, User.NexusId, id);

        var collection = tx.TempId();
        tx.Add(collection, CollectionMetadata.CollectionId, CollectionId.From(id));
        tx.Add(collection, CollectionMetadata.Slug, CollectionSlug.From($"slug{id}"));
        tx.Add(collection, CollectionMetadata.Name, "Night City Essentials");
        tx.Add(collection, CollectionMetadata.Author, user);

        var revision = tx.TempId();
        tx.Add(revision, CollectionRevisionMetadata.RevisionId, RevisionId.From(id));
        tx.Add(revision, CollectionRevisionMetadata.RevisionNumber, RevisionNumber.From(3));
        tx.Add(revision, CollectionRevisionMetadata.Collection, collection);

        foreach (var loadout in loadouts)
        {
            var group = tx.TempId();
            tx.Add(group, LoadoutItem.Name, "Night City Essentials");
            tx.Add(group, LoadoutItem.Loadout, loadout.LoadoutId);
            tx.Add(group, LoadoutItemGroup.Group, Null.Instance);
            tx.Add(group, CollectionGroup.IsReadOnly, true);
            tx.Add(group, NexusCollectionLoadoutGroup.Collection, collection);
            tx.Add(group, NexusCollectionLoadoutGroup.Revision, revision);
        }

        var result = await tx.Commit();
        return CollectionRevisionMetadata.Load(result.Db, result[revision]);
    }
}
