using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Hashing;
using System.Text;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.GC;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.Collections.Json;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Library;
using NexusMods.Abstractions.Library.Installers;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Networking.NexusWebApi;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Collections;

using ModAndDownload = (Mod Mod, CollectionDownload.ReadOnly Download);

/// <summary>
/// Job for installing a collection.
/// </summary>
public class InstallCollectionJob : IJobDefinitionWithStart<InstallCollectionJob, NexusCollectionLoadoutGroup.ReadOnly>
{ 
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
    public required NexusModsCollectionLibraryFile.ReadOnly SourceCollection { get; init; }
    public required CollectionRevisionMetadata.ReadOnly RevisionMetadata { get; init; }
    public required CollectionDownload.ReadOnly[] Items { get; init; }
    public required Optional<NexusCollectionLoadoutGroup.ReadOnly> Group { get; init; }

    public required IServiceProvider ServiceProvider { get; init; }
    public required IFileStore FileStore { get; init; }
    public required ILibraryService LibraryService { get; init; }
    public required ILoadoutManager LoadoutManager { get; init; }
    public required IConnection Connection { get; init; }
    public required LoadoutId TargetLoadout { get; init; }
    public required NexusModsLibrary NexusModsLibrary { get; init; }
    public required ILogger Logger { get; init; }

    /// <summary>
    /// Order rules of the collection that were left out because they contradict its other rules. Set by the job.
    /// </summary>
    public IReadOnlyList<CollectionOrderConflict> OrderConflicts { get; private set; } = [];

    /// <summary>
    /// The mods that couldn't be installed. The job carries on with the others.
    /// </summary>
    public ConcurrentBag<FailedMod> Failures { get; } = [];
#pragma warning restore CS1591 // Missing XML comment for publicly visible type or member

    /// <summary>
    /// Factory.
    /// </summary>
    public static IJobTask<InstallCollectionJob, NexusCollectionLoadoutGroup.ReadOnly> Create(
        IServiceProvider provider,
        LoadoutId target,
        NexusModsCollectionLibraryFile.ReadOnly source,
        CollectionRevisionMetadata.ReadOnly revisionMetadata,
        CollectionDownload.ReadOnly[] items)
    {
        var connection = provider.GetRequiredService<IConnection>();
        var group = CollectionDownloader.GetCollectionGroup(revisionMetadata, target, connection.Db);

        var monitor = provider.GetRequiredService<IJobMonitor>();

        var job = new InstallCollectionJob
        {
            Group = group,
            Items = items,
            TargetLoadout = target,
            SourceCollection = source,
            RevisionMetadata = revisionMetadata,
            ServiceProvider = provider,
            Connection = connection,
            FileStore = provider.GetRequiredService<IFileStore>(),
            LibraryService = provider.GetRequiredService<ILibraryService>(),
            LoadoutManager = provider.GetRequiredService<ILoadoutManager>(),
            NexusModsLibrary = provider.GetRequiredService<NexusModsLibrary>(),
            Logger = provider.GetRequiredService<ILogger<InstallCollectionJob>>(),
        };

        return monitor.Begin<InstallCollectionJob, NexusCollectionLoadoutGroup.ReadOnly>(job);
    }

    /// <summary>
    /// Installs the collection.
    /// </summary>
    public async ValueTask<NexusCollectionLoadoutGroup.ReadOnly> StartAsync(IJobContext<InstallCollectionJob> context)
    {
        Logger.LogInformation("Starting installation of `{CollectionName}/{RevisionNumber}`", RevisionMetadata.Collection.Name, RevisionMetadata.RevisionNumber);

        var g = Group.Convert(static x => x.AsCollectionGroup());
        var items = Items
            .Where(item => !CollectionDownloader.GetStatus(item, g, Connection.Db).IsInstalled(out _))
            .ToArray();

        var skipCount = Items.Length - items.Length;
        if (skipCount > 0) Logger.LogInformation("Skipping `{Count}` already installed items for `{CollectionName}/{RevisionNumber}`", skipCount, RevisionMetadata.Collection.Name, RevisionMetadata.RevisionNumber);

        var isFullyDownloaded = CollectionDownloader.IsFullyDownloaded(items, db: Connection.Db);
        if (!isFullyDownloaded) throw new InvalidOperationException("The collection hasn't fully been downloaded!");

        var allRequiredItems = CollectionDownloader.GetItems(RevisionMetadata, CollectionDownloader.ItemType.Required);
        var wasInstalled = g.HasValue && CollectionDownloader.IsFullyInstalled(allRequiredItems, g, Connection.Db);

        var root = await NexusModsLibrary.ParseCollectionJsonFile(SourceCollection, context.CancellationToken);
        var modsAndDownloads = GatherDownloads(items, root);

        NexusCollectionLoadoutGroup.ReadOnly collectionGroup;
        if (Group.HasValue)
        {
            collectionGroup = Group.Value;
        }
        else
        {
            using var tx = Connection.BeginTransaction() ;
            var group = new NexusCollectionLoadoutGroup.New(tx, out var id)
            {
                CollectionId = RevisionMetadata.Collection,
                RevisionId = RevisionMetadata,
                LibraryFileId = SourceCollection,
                CollectionGroup = new CollectionGroup.New(tx, id)
                {
                    IsReadOnly = true,
                    LoadoutItemGroup = new LoadoutItemGroup.New(tx, id)
                    {
                        IsGroup = true,
                        LoadoutItem = new LoadoutItem.New(tx, id)
                        {
                            Name = RevisionMetadata.Collection.Name,
                            LoadoutId = TargetLoadout,
                            IsDisabled = true,
                        },
                    },
                },
            };

            var groupResult = await tx.Commit();
            collectionGroup = groupResult.Remap(group);
        }

        var loadout = Loadout.Load(Connection.Db, TargetLoadout);
        var game = (loadout.InstallationInstance.Game as IGame)!;
        var fallbackInstaller = FallbackCollectionDownloadInstaller.Create(ServiceProvider, loadout, game);

        // Installers with saved choices can check for files of the other mods, so they run last
        foreach (var batch in modsAndDownloads.GroupBy(static x => x.Mod.Choices is { Type: ChoicesType.fomod }).OrderBy(static batch => batch.Key))
        {
            await Parallel.ForEachAsync(batch, context.CancellationToken, async (modAndDownload, _) =>
            {
                try
                {
                    Logger.LogDebug("Installing `{DownloadName}` (index={Index}) into `{CollectionName}/{RevisionNumber}`", modAndDownload.Mod.Name, modAndDownload.Download.ArrayIndex, RevisionMetadata.Collection.Name, RevisionMetadata.RevisionNumber);
                    await InstallMod(modAndDownload, collectionGroup, fallbackInstaller, game.GetFallbackCollectionInstallDirectory(loadout.InstallationInstance));
                }
                catch (Exception e)
                {
                    Logger.LogError(e, "Failed to install `{DownloadName}` (index={Index}) into `{CollectionName}/{RevisionNumber}`", modAndDownload.Mod.Name, modAndDownload.Download.ArrayIndex, RevisionMetadata.Collection.Name, RevisionMetadata.RevisionNumber);
                    Failures.Add(FailedMod.Create(modAndDownload.Mod.Name, e));
                }
            });
        }

        await AddLoadOrderFiles(root, game, collectionGroup);

        // The collection is added switched off, and switched on once it's complete. From then on, that's the user's choice.
        if (!wasInstalled && CollectionDownloader.IsFullyInstalled(allRequiredItems, collectionGroup.AsCollectionGroup(), Connection.Db))
        {
            using var tx = Connection.BeginTransaction();
            tx.Retract(collectionGroup.Id, LoadoutItem.Disabled, Null.Instance);
            await tx.Commit();
        }

        OrderConflicts = await LoadoutManager.ApplyCollectionDownloadRules(collectionGroup);
        foreach (var conflict in OrderConflicts)
        {
            Logger.LogWarning("Left out the order rule `{Before}` before `{After}` of `{CollectionName}/{RevisionNumber}`: it contradicts other rules of the collection",
                conflict.Before, conflict.After, RevisionMetadata.Collection.Name, RevisionMetadata.RevisionNumber);
        }

        return NexusCollectionLoadoutGroup.Load(Connection.Db, collectionGroup.Id);
    }

    /// <summary>
    /// Name of the group that holds the files a game writes for the collection's load orders.
    /// </summary>
    public const string LoadOrderGroupName = "Load order";

    /// <summary>
    /// Adds the files that apply the collection's named load orders (such as Cyberpunk 2077's
    /// <c>archive/pc/mod/modlist.txt</c>) in their own group inside the collection, replacing the ones an earlier run
    /// added.
    /// </summary>
    private async Task AddLoadOrderFiles(CollectionRoot root, IGame game, NexusCollectionLoadoutGroup.ReadOnly collectionGroup)
    {
        if (game is not IHaveCollectionLoadOrderFiles loadOrderGame) return;

        var loadOrders = root.NamedLoadOrders.ToDictionary(
            static order => order.Id,
            static IReadOnlyList<string> (order) => order.Entries.Select(static entry => entry.Id).ToArray()
        );
        var files = loadOrderGame.CollectionLoadOrderFiles(loadOrders);

        var entries = new List<ArchivedFileEntry>();
        var streams = new List<MemoryStreamFactory>();
        var hashed = files.Select(file =>
        {
            var bytes = Encoding.UTF8.GetBytes(file.Text);
            var hash = Hash.From(XxHash3.HashToUInt64(bytes));
            var size = Size.From((ulong)bytes.Length);
            var stream = new MemoryStreamFactory(file.Path.Path, new MemoryStream(bytes, writable: false));
            streams.Add(stream);
            entries.Add(new ArchivedFileEntry(stream, hash, size));
            return (file.Path, Hash: hash, Size: size);
        }).ToArray();

        // The files are stored before the records that use them are saved
        await using var heldOffCleanup = await ServiceProvider.GetRequiredService<IGarbageCollectorRunner>().HoldOffAsync();

        try
        {
            if (entries.Count > 0) await FileStore.BackupFiles(entries, deduplicate: true);
        }
        finally
        {
            foreach (var stream in streams) stream.Dispose();
        }

        using var tx = Connection.BeginTransaction();
        var previous = collectionGroup.AsCollectionGroup().AsLoadoutItemGroup().Children
            .Where(child => child.Name == LoadOrderGroupName && child.TryGetAsLoadoutItemGroup(out _))
            .ToArray();
        foreach (var group in previous) tx.Delete(group.Id, recursive: true);

        if (hashed.Length > 0)
        {
            var group = new LoadoutItemGroup.New(tx, out var groupId)
            {
                IsGroup = true,
                LoadoutItem = new LoadoutItem.New(tx, groupId)
                {
                    Name = LoadOrderGroupName,
                    LoadoutId = TargetLoadout,
                    ParentId = collectionGroup.Id,
                },
            };

            foreach (var (path, hash, size) in hashed)
            {
                _ = new LoadoutFile.New(tx, out var fileId)
                {
                    LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, fileId)
                    {
                        TargetPath = path.ToGamePathParentTuple(TargetLoadout),
                        LoadoutItem = new LoadoutItem.New(tx, fileId)
                        {
                            Name = path.FileName,
                            LoadoutId = TargetLoadout,
                            ParentId = group.Id,
                        },
                    },
                    Hash = hash,
                    Size = size,
                };
            }
        }

        if (previous.Length > 0 || hashed.Length > 0) await tx.Commit();
    }

    private IJobTask<InstallCollectionDownloadJob, LoadoutItemGroup.ReadOnly> InstallMod(
        ModAndDownload modAndDownload,
        NexusCollectionLoadoutGroup.ReadOnly collectionGroup,
        ILibraryItemInstaller? fallbackInstaller,
        Optional<GamePath> fallbackCollectionInstallDirectory)
    {
        var monitor = ServiceProvider.GetRequiredService<IJobMonitor>();

        var job = new InstallCollectionDownloadJob
        {
            Logger = ServiceProvider.GetRequiredService<ILogger<InstallCollectionJob>>(),
            Item = modAndDownload.Download,
            CollectionMod = modAndDownload.Mod,
            Group = collectionGroup.AsCollectionGroup(),
            TargetLoadout = TargetLoadout,
            SourceCollection = SourceCollection,

            ServiceProvider = ServiceProvider,
            Connection = Connection,
            FileStore = FileStore,
            LibraryService = LibraryService,
            LoadoutManager = LoadoutManager,

            FallbackInstaller = fallbackInstaller,
            FallbackCollectionInstallDirectory = fallbackCollectionInstallDirectory,
        };

        return monitor.Begin<InstallCollectionDownloadJob, LoadoutItemGroup.ReadOnly>(job);
    }

    private static List<ModAndDownload> GatherDownloads(CollectionDownload.ReadOnly[] items, CollectionRoot root)
    {
        var map = items.ToDictionary(static download => download.ArrayIndex, static download => download);
        var list = new List<ModAndDownload>();

        foreach (var kv in map)
        {
            var (index, download) = kv;
            var mod = root.Mods[index];

            list.Add((mod, download));
        }

        return list;
    }
}
