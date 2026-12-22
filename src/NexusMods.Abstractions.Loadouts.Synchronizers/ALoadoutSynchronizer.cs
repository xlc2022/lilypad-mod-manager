using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using CommunityToolkit.HighPerformance.Buffers;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.GC;
using NexusMods.Abstractions.Loadouts.Files.Diff;
using NexusMods.Abstractions.Loadouts.Sorting;
using NexusMods.Abstractions.Loadouts.Synchronizers.Rules;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.IndexSegments;
using NexusMods.MnemonicDB.Abstractions.Query;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Native;
using NexusMods.Native.FileStore;
using NexusMods.Native.FileSystems;
using NexusMods.Native.Loadouts;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Loadouts;
using Reloaded.Memory.Extensions;

namespace NexusMods.Abstractions.Loadouts.Synchronizers;

using DiskState = Entities<DiskStateEntry.ReadOnly>;

/// <summary>
/// Base class for loadout synchronizers, provides some common functionality. Does not have to be user,
/// but reduces a lot of boilerplate, and is highly recommended.
/// </summary>
public partial class ALoadoutSynchronizer : ILoadoutSynchronizer
{
    /// <summary>
    /// We'll limit backups to 5GB, for now we should never see much more than this
    /// of modified game files.
    /// </summary>
    private static Size MaximumBackupSize => Size.GB * 5;
    
    private readonly ScopedAsyncLock _lock = new();
    private readonly IFileStore _fileStore;
    private readonly NativeFileStore _nativeFileStore;

    protected readonly ILogger Logger;
    private readonly ISorter _sorter;
    private readonly IGarbageCollectorRunner _garbageCollectorRunner;
    private readonly ISynchronizerService _synchronizerService;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILoadoutManager _loadoutManager;
    private readonly IGameLocationsService _gameLocationsService;
    private readonly IGameRegistry _gameRegistry;

    private readonly StringPool _fileNamePool = new();

    /// <summary>
    /// Connection.
    /// </summary>
    protected readonly IConnection Connection;

    private readonly IJobMonitor _jobMonitor;
    private readonly IFileHashesService _fileHashService;

    /// <summary>
    /// Loadout synchronizer base constructor.
    /// </summary>
    protected ALoadoutSynchronizer(
        IServiceProvider serviceProvider,
        ILogger logger,
        IFileStore fileStore,
        ISorter sorter,
        IConnection conn,
        IFileHashesService fileHashService,
        IGarbageCollectorRunner garbageCollectorRunner)
    {
        _serviceProvider = serviceProvider;
        _synchronizerService = serviceProvider.GetRequiredService<ISynchronizerService>();
        _jobMonitor = serviceProvider.GetRequiredService<IJobMonitor>();
        _loadoutManager = serviceProvider.GetRequiredService<ILoadoutManager>();
        _gameLocationsService = serviceProvider.GetRequiredService<IGameLocationsService>();
        _gameRegistry = serviceProvider.GetRequiredService<IGameRegistry>();

        _nativeFileStore = serviceProvider.GetRequiredService<NativeFileStore>();
        _fileHashService = fileHashService;

        Logger = logger;
        _fileStore = fileStore;
        _sorter = sorter;
        Connection = conn;
        _garbageCollectorRunner = garbageCollectorRunner;
    }

    /// <summary>
    /// Helper constructor that takes only a service provider, and resolves the dependencies from it.
    /// </summary>
    /// <param name="provider"></param>
    protected ALoadoutSynchronizer(IServiceProvider provider) : this(
        provider,
        provider.GetRequiredService<ILogger<ALoadoutSynchronizer>>(),
        provider.GetRequiredService<IFileStore>(),
        provider.GetRequiredService<ISorter>(),
        provider.GetRequiredService<IConnection>(),
        provider.GetRequiredService<IFileHashesService>(),
        provider.GetRequiredService<IGarbageCollectorRunner>()
    ) { }

    /// <summary>
    /// Deletes the folders that lost their last known file.
    /// </summary>
    private static async Task CleanDirectories(HashSet<GamePath> foldersWithDeletedFiles, DiskState newDiskState, GameInstallation installation)
    {
        if (foldersWithDeletedFiles.Count == 0) return;
        var locations = installation.Locations;
        var used = newDiskState.Select(static entry => ((GamePath)entry.Path).Parent).ToHashSet();
        await Task.Run(() => GameFolderWriter.Tidy(
            foldersWithDeletedFiles.Select(folder => InGameFolder(folder, locations)),
            used.Select(folder => InGameFolder(folder, locations))
        ));
    }

    private static GameFolderPath InGameFolder(GamePath path, GameLocations locations) => new(locations[path.LocationId].Path, path.Path);

    /// <summary>
    /// Where a file is on disk. The loadout can spell a path with other casing than the disk, which are two different
    /// files on Linux but one and the same for the app and for the game.
    /// </summary>
    private static AbsolutePath ResolveOnDisk(GamePath path, GameLocations locations) => DiskCasing.Resolve([(locations[path.LocationId].Path, path.Path)])[0];

#region ILoadoutSynchronizer Implementation

    /// <summary>
    /// Gets or creates the override group.
    /// </summary>
    protected LoadoutOverridesGroupId GetOrCreateOverridesGroup(ITransaction tx, Loadout.ReadOnly loadout)
    {
        if (LoadoutOverridesGroup.FindByOverridesFor(loadout.Db, loadout.Id).TryGetFirst(out var found))
            return found;

        var newOverrides = new LoadoutOverridesGroup.New(tx, out var id)
        {
            OverridesForId = loadout,
            LoadoutItemGroup = new LoadoutItemGroup.New(tx, id)
            {
                IsGroup = true,
                LoadoutItem = new LoadoutItem.New(tx, id)
                {
                    Name = "Overrides",
                    LoadoutId = loadout.Id,
                },
            },
        };

        return newOverrides.Id;
    }

    private class LoadoutItemGroupComparer : IEqualityComparer<LoadoutItemGroup.ReadOnly>, IAlternateEqualityComparer<EntityId, LoadoutItemGroup.ReadOnly>
    {
        public static readonly IEqualityComparer<LoadoutItemGroup.ReadOnly> Instance = new LoadoutItemGroupComparer();

        public bool Equals(LoadoutItemGroup.ReadOnly x, LoadoutItemGroup.ReadOnly y) => x.Id.Equals(y.Id);
        public int GetHashCode(LoadoutItemGroup.ReadOnly item) => item.Id.GetHashCode();
        public bool Equals(EntityId alternate, LoadoutItemGroup.ReadOnly other) => other.Id.Equals(alternate);
        public int GetHashCode(EntityId alternate) => alternate.GetHashCode();
        public LoadoutItemGroup.ReadOnly Create(EntityId alternate) => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public Dictionary<GamePath, SyncNode> BuildSyncTree<T>(T latestDiskState, T previousDiskState, Loadout.ReadOnly loadout) where T : IEnumerable<PathPartPair>
    {
        return PlanSyncTree(AsList(latestDiskState), AsList(previousDiskState), GetLoadoutFiles(loadout));
    }

    private List<LoadoutFilePart> GetLoadoutFiles(Loadout.ReadOnly loadout)
    {
        var loadoutFiles = new List<LoadoutFilePart>();
        foreach (var tuple in WinningFilesQuery(Connection.Db, loadout))
        {
            var itemType = ToItemType(tuple.ItemType);
            var part = itemType switch
            {
                LoadoutSourceItemType.Loadout => new SyncNodePart
                {
                    EntityId = tuple.Id,
                    Hash = tuple.Hash,
                    Size = tuple.Size,
                    LastModifiedTicks = 0,
                },
                LoadoutSourceItemType.Intrinsic => default(SyncNodePart),
                _ => new SyncNodePart
                {
                    Hash = tuple.Hash,
                    Size = tuple.Size,
                    LastModifiedTicks = 0,
                },
            };

            loadoutFiles.Add(new LoadoutFilePart(new GamePath(tuple.Location, tuple.Path), part, itemType, tuple.Id));
        }

        return loadoutFiles;
    }

    private static IReadOnlyList<PathPartPair> AsList(IEnumerable<PathPartPair> pairs) => pairs as IReadOnlyList<PathPartPair> ?? pairs.ToList();

    /// <summary>
    /// A file the loadout wants in the game folder.
    /// </summary>
    /// <param name="Path">Where it goes.</param>
    /// <param name="Part">Its contents (empty for an intrinsic file).</param>
    /// <param name="Type">What it comes from.</param>
    /// <param name="Id">The loadout item, for messages.</param>
    private readonly record struct LoadoutFilePart(GamePath Path, SyncNodePart Part, LoadoutSourceItemType Type, EntityId Id);

    /// <summary>
    /// Matches the three states by path and decides every path's actions, in the Rust library
    /// (<see cref="NativeSyncPlanner"/>). Only the file store check and the game's ignore list are evaluated here, and
    /// sent as flags.
    /// </summary>
    private Dictionary<GamePath, SyncNode> PlanSyncTree(IReadOnlyList<PathPartPair> disk, IReadOnlyList<PathPartPair> previous, IReadOnlyList<LoadoutFilePart> loadout)
    {
        var archived = new Dictionary<Hash, bool>();
        bool IsArchived(Hash hash)
        {
            if (hash == Hash.Zero) return false;
            ref var known = ref CollectionsMarshal.GetValueRefOrAddDefault(archived, hash, out var exists);
            if (!exists) known = HaveArchive(hash);
            return known;
        }

        var diskFiles = new SyncStateFile[disk.Count];
        for (var i = 0; i < disk.Count; i++)
            diskFiles[i] = ToStateFile(disk[i]);

        var previousFiles = new SyncStateFile[previous.Count];
        for (var i = 0; i < previous.Count; i++)
            previousFiles[i] = ToStateFile(previous[i]);

        var loadoutFiles = new SyncLoadoutFile[loadout.Count];
        for (var i = 0; i < loadout.Count; i++)
        {
            var file = loadout[i];
            loadoutFiles[i] = new SyncLoadoutFile(
                file.Path.LocationId.Value,
                file.Path.Path.ToString(),
                file.Part.Hash.Value,
                (SyncItemKind)file.Type,
                IsArchived(file.Part.Hash),
                file.Type != LoadoutSourceItemType.Deleted && IsIgnoredBackupPath(file.Path));
        }

        var plan = NativeSyncPlanner.Plan(diskFiles, previousFiles, loadoutFiles);

        foreach (var duplicate in plan.Duplicates)
            Logger.LogWarning("Duplicate file for `{Path}`: {Item}", loadout[duplicate].Path, loadout[duplicate].Id);

        var tree = new Dictionary<GamePath, SyncNode>(plan.Nodes.Length);
        foreach (var node in plan.Nodes)
        {
            var syncNode = new SyncNode
            {
                Signature = (Signature)node.Signature,
                Actions = (Actions)node.Actions,
            };

            GamePath path = default;
            if (node.Disk >= 0)
            {
                path = disk[node.Disk].Path;
                syncNode.Disk = disk[node.Disk].Part;
            }

            if (node.Previous >= 0)
            {
                path = previous[node.Previous].Path;
                syncNode.Previous = previous[node.Previous].Part;
            }

            if (node.Loadout >= 0)
            {
                path = loadout[node.Loadout].Path;
                syncNode.Loadout = loadout[node.Loadout].Part;
                syncNode.SourceItemType = loadout[node.Loadout].Type;
            }

            // The game writes files at a filtered path itself, so their contents aren't worth a backup
            if (syncNode.Actions.HasFlag(Actions.BackupFile) && GamePathFilter.ShouldFilter(path))
            {
                syncNode.Actions &= ~Actions.BackupFile;
                if (syncNode.Actions == 0) syncNode.Actions = Actions.DoNothing;
            }

            tree.Add(path, syncNode);
        }

        return tree;

        SyncStateFile ToStateFile(PathPartPair pair) => new(
            pair.Path.LocationId.Value,
            pair.Path.Path.ToString(),
            pair.Part.Hash.Value,
            IsArchived(pair.Part.Hash),
            IsIgnoredBackupPath(pair.Path));
    }

    /// <inheritdoc />
    public async Task<Dictionary<GamePath, SyncNode>> BuildSyncTree(Loadout.ReadOnly loadout)
    {
        var metadata = await ReindexState(loadout.InstallationInstance);

        var currentItems = GetDiskStateForGame(metadata);
        var loadoutFiles = GetLoadoutFiles(loadout);
        var prevItems = metadata.Contains(Sdk.Games.GameInstallMetadata.LastSyncedLoadout)
            ? ((ILoadoutSynchronizer)this).GetPreviouslyAppliedDiskState(metadata)
            : GetReplaceableOriginalFiles(currentItems, loadoutFiles, loadout, metadata);

        return PlanSyncTree(currentItems, prevItems, loadoutFiles);
    }

    /// <summary>
    /// The previous state when no loadout is applied: the original files on disk that the loadout has its own version
    /// of. They count as put there by the app, so the loadout's files replace them. All other files on disk are the
    /// user's, or are original files the app can't recognize, and are kept as external changes.
    /// </summary>
    private List<PathPartPair> GetReplaceableOriginalFiles(List<PathPartPair> disk, List<LoadoutFilePart> loadoutFiles, Loadout.ReadOnly loadout, GameInstallMetadata.ReadOnly metadata)
    {
        var originalFiles = GetVersionFiles(loadout);
        foreach (var (path, part) in GetUnconfirmedOriginalFiles(metadata, loadout.LocatorIds.ToArray()))
            AddVersionFile(originalFiles, path, part.Hash);

        // The game's own files, such as load orders, are generated and have rules of their own
        var loadoutPaths = loadoutFiles
            .Where(static file => file.Type != LoadoutSourceItemType.Intrinsic)
            .Select(static file => file.Path)
            .ToHashSet();

        return disk
            .Where(file => loadoutPaths.Contains(file.Path) && originalFiles.TryGetValue(file.Path, out var hashes) && hashes.Contains(file.Part.Hash))
            .ToList();
    }

    /// <summary>
    /// If neither the hash database nor the store confirmed the files of the installed version, the best guess for its
    /// original files is what was in the game folder before the app first managed it. Empty otherwise.
    /// </summary>
    private IEnumerable<PathPartPair> GetUnconfirmedOriginalFiles(GameInstallMetadata.ReadOnly metadata, LocatorId[] locatorIds)
    {
        if (LocalGameFile.FindByGame(metadata.Db, metadata).Any(LocalGameFile.IsStoreConfirmed)) return [];
        if (_fileHashService.IsKnownVersion((metadata.Store, locatorIds))) return [];
        if (!metadata.Contains(Sdk.Games.GameInstallMetadata.InitialDiskStateTransaction)) return [];

        return ((ILoadoutSynchronizer)this)
            .GetDiskStateForGameAsOf(metadata, TxId.From(metadata.InitialDiskStateTransaction.Id.Value))
            .Where(static file => file.Path.LocationId == LocationId.Game);
    }

    /// <summary>
    /// This is a highly optimized way to load all the disk state for a game. It's a sorted merge
    /// join over all the required attributes for the results
    /// </summary>
    public unsafe List<PathPartPair> GetDiskStateForGame(Sdk.Games.GameInstallMetadata.ReadOnly metadata)
    {
        var db = metadata.Db;
        var pairs = new List<PathPartPair>();
        var mainAttrId = db.AttributeCache.GetAttributeId(DiskStateEntry.GameId.Id);
        var pathAttrId = db.AttributeCache.GetAttributeId(DiskStateEntry.Path.Id);
        var hashAttrId = db.AttributeCache.GetAttributeId(DiskStateEntry.Hash.Id);
        var sizeAttrId = db.AttributeCache.GetAttributeId(DiskStateEntry.Size.Id);
        var lastModifiedAttrId = db.AttributeCache.GetAttributeId(DiskStateEntry.LastModified.Id);
        
        // We start with a single reference iterator, that points to the game data we are trying to access
        // Since this data will return results sorted by E (entry Id) we can merge join to any other data 
        // that is sorted in the same order
        using var iterator = db.LightweightDatoms(SliceDescriptor.Create(mainAttrId, metadata));
        
        // Now we have iterators for each field to load
        using var pathIterator = db.LightweightDatoms(SliceDescriptor.Create(pathAttrId));
        using var hashIterator = db.LightweightDatoms(SliceDescriptor.Create(hashAttrId));
        using var sizeIterator = db.LightweightDatoms(SliceDescriptor.Create(sizeAttrId));
        using var lastModifiedIterator = db.LightweightDatoms(SliceDescriptor.Create(lastModifiedAttrId));
        
        // For each entry in the main iterator
        while (iterator.MoveNext())
        {
            // Fast-forward the other iterators to the same entry
            pathIterator.FastForwardTo(iterator.KeyPrefix.E);
            hashIterator.FastForwardTo(iterator.KeyPrefix.E);
            sizeIterator.FastForwardTo(iterator.KeyPrefix.E);
            lastModifiedIterator.FastForwardTo(iterator.KeyPrefix.E);
            
            // Get the location id for the path
            var locationId = MemoryMarshal.Read<LocationId>(pathIterator.ValueSpan.SliceFast(sizeof(EntityId)));
            var pathSpan = pathIterator.ValueSpan.SliceFast(sizeof(EntityId) + sizeof(LocationId));
            // The number of paths in a loadout don't often change much, so we'll put them all through a cache pool, which will
            // allow us to not have to create UTF16 strings on every load of the data
            var pathStr = _fileNamePool.GetOrAdd(pathSpan, Encoding.UTF8);
            var gamePath = new GamePath(locationId, RelativePath.CreateUnsafe(pathStr));

            var pathPartPair = new PathPartPair
            {
                Path = gamePath,
                Part = new SyncNodePart
                {
                    EntityId = iterator.KeyPrefix.E,
                    Hash = MemoryMarshal.Read<Hash>(hashIterator.ValueSpan),
                    Size = MemoryMarshal.Read<Size>(sizeIterator.ValueSpan),
                    LastModifiedTicks = MemoryMarshal.Read<long>(lastModifiedIterator.ValueSpan),
                },
            };
            pairs.Add(pathPartPair);
        }
        return pairs;
    }

    /// <summary>
    /// Converts Mnemonic db disk state entries to path part pairs.
    /// </summary>
    /// <param name="entries"></param>
    /// <returns></returns>
    private IEnumerable<PathPartPair> DiskStateToPathPartPair<T>(T entries) 
        where T : IEnumerable<DiskStateEntry.ReadOnly>
    {
         
        
        foreach (var entry in entries)
        {
            yield return new PathPartPair
            {
                Path = entry.Path,
                Part = new SyncNodePart
                {
                    EntityId = entry.Id,
                    Hash = entry.Hash,
                    Size = entry.Size,
                    LastModifiedTicks = entry.LastModified.UtcTicks,
                },
            };
        }
    }

    /// <inheritdoc />
    public async Task<Loadout.ReadOnly> RunActions(Dictionary<GamePath, SyncNode> syncTree, Loadout.ReadOnly loadout, SynchronizeLoadoutJob? job = null)
    {
        // Files are backed up before the records that use them are saved
        await using var heldOffCleanup = await _garbageCollectorRunner.HoldOffAsync();
        using var _ = await _lock.LockAsync();
        using var tx = Connection.BeginTransaction();
        var gameMetadataId = loadout.InstallationId;
        var locations = loadout.InstallationInstance.Locations;
        HashSet<GamePath> foldersWithDeletedFiles = [];
        EntityId? overridesGroup = null;

        foreach (var action in ActionsInOrder)
        {
            switch (action)
            {
                case Actions.DoNothing:
                    break;

                case Actions.BackupFile:
                    job?.SetStatus("Backing up files");
                    await ActionBackupNewFiles(loadout.InstallationInstance, loadout.InstallationId, syncTree);
                    KeepReplacedOriginalFiles(syncTree, loadout, tx);
                    break;

                case Actions.IngestFromDisk:
                    job?.SetStatus("Adding external changes");
                    ActionIngestFromDisk(syncTree, loadout, tx, ref overridesGroup);
                    break;
                
                case Actions.AdaptLoadout:
                    job?.SetStatus("Updating loadout");
                    await AdaptLoadout(syncTree, locations, loadout, tx);
                    break;

                case Actions.DeleteFromDisk:
                    await ActionDeleteAndExtract(syncTree, locations, tx, gameMetadataId, foldersWithDeletedFiles, job);
                    break;

                case Actions.ExtractToDisk:
                    // Done together with the deletes
                    break;
                
                case Actions.WriteIntrinsic:
                    job?.SetStatus("Writing intrinsic files");
                    try
                    {
                        await ActionWriteIntrinsics(syncTree, locations, tx, loadout);
                    }
                    catch
                    {
                        // The game folder is already changed. Without its new state, undoing the change in the loadout
                        // would take the files deleted above for ones the user deleted.
                        RecordStateLeftByApp();
                        await tx.Commit();
                        throw;
                    }
                    break;

                case Actions.AddReifiedDelete:
                    job?.SetStatus("Updating deleted files");
                    ActionAddReifiedDelete(syncTree, loadout, tx, ref overridesGroup);
                    break;

                case Actions.WarnOfUnableToExtract:
                    WarnOfUnableToExtract(syncTree);
                    break;

                case Actions.WarnOfConflict:
                    WarnOfConflict(syncTree);
                    break;
                
                default:
                    throw new InvalidOperationException($"Unknown action: {action}");
            }
        }

        job?.SetStatus("Recording changes");
        
        RecordStateLeftByApp();
        tx.Add(loadout.Id, Loadout.LastAppliedDateTime, DateTime.UtcNow);
        await tx.Commit();

        loadout = loadout.Rebase();
        var newState = DiskStateEntry.FindByGame(loadout.Db, loadout.Installation);

        // Clean up empty directories
        await CleanDirectories(foldersWithDeletedFiles, newState, loadout.InstallationInstance);

        job?.SetStatus("Archive Cleanup");
        await _garbageCollectorRunner.RunAsync();


        return loadout;

        void RecordStateLeftByApp()
        {
            tx.Add(gameMetadataId, Sdk.Games.GameInstallMetadata.LastSyncedLoadout, loadout.Id);
            tx.Add(gameMetadataId, Sdk.Games.GameInstallMetadata.LastSyncedLoadoutTransaction, EntityId.From(tx.ThisTxId.Value));
            tx.Add(gameMetadataId, Sdk.Games.GameInstallMetadata.LastScannedDiskStateTransaction, EntityId.From(tx.ThisTxId.Value));
        }
    }

    private static async Task<byte[]> GenerateIntrinsic(IIntrinsicFile file, Dictionary<GamePath, SyncNode> syncTree, Loadout.ReadOnly loadout)
    {
        using var stream = new MemoryStream();
        await file.Write(stream, loadout, syncTree);
        return stream.ToArray();
    }

    private async Task ActionWriteIntrinsics(Dictionary<GamePath, SyncNode> syncTree, GameLocations gameLocations, IMainTransaction tx, Loadout.ReadOnly loadout)
    {
        var intrinsicFiles = IntrinsicFiles(loadout);
        foreach (var (path, node) in syncTree)
        {
            if (!node.Actions.HasFlag(Actions.WriteIntrinsic)) continue;
            if (node.SourceItemType != LoadoutSourceItemType.Intrinsic) throw new Exception("WriteIntrinsic should only be called on intrinsic files");

            var contents = await GenerateIntrinsic(intrinsicFiles[path], syncTree, loadout);
            var hash = contents.xxHash3();
            if (node.HaveDisk && node.Disk.Hash == hash) continue;

            var resolvedPath = ResolveOnDisk(path, gameLocations);
            resolvedPath.Parent.CreateDirectory();
            await resolvedPath.WriteAllBytesAsync(contents);

            // Without this, the next sync takes the file for one that was changed outside the app
            RecordFile(tx, loadout.InstallationId, path, node, hash, Size.FromLong(contents.Length), resolvedPath.FileInfo.LastWriteTimeUtc);
        }
    }

    private async Task AdaptLoadout(Dictionary<GamePath, SyncNode> syncTree, GameLocations gameLocations, Loadout.ReadOnly loadout, IMainTransaction tx)
    {
        var intrinsicFiles = IntrinsicFiles(loadout);
        foreach (var (path, node) in syncTree)
        {
            if (!node.Actions.HasFlag(Actions.AdaptLoadout)) continue;
            if (node.SourceItemType != LoadoutSourceItemType.Intrinsic) throw new Exception("AdaptLoadout should only be called on intrinsic files");

            var instance = intrinsicFiles[path];
            var resolvedPath = ResolveOnDisk(path, gameLocations);
            await using var stream = resolvedPath.Read();
            await instance.Ingest(stream, loadout, syncTree, tx);
        }
    }

    /// <summary>
    /// Updates the locator IDs on the loadout if the game has been updated by the store.
    /// This should be called before building the sync tree.
    /// </summary>
    private async ValueTask<Loadout.ReadOnly> UpdateLocatorIds(Loadout.ReadOnly loadout)
    {
        var locator = loadout.InstallationInstance.LocatorResult.Locator;
        if (!locator.TryLocate(loadout.Game, out var gameLocatorResult))
        {
            // NOTE(erri120): It would be very odd if we re-query the game, and it's not installed anymore
            Logger.LogCritical("Found no installation of the game `{Store}`/`{Game}` anymore!", loadout.Installation.Store, loadout.Game.DisplayName);
            return loadout;
        }

        var metadataLocatorIds = gameLocatorResult.LocatorIds;
        var newLocatorIds = metadataLocatorIds.Distinct().ToArray();

        if (newLocatorIds.Length != metadataLocatorIds.Length)
            Logger.LogWarning("Found duplicate locator IDs `{LocatorIds}` on gameLocatorResult for game `{Game}` while updating locator IDs", metadataLocatorIds, loadout.InstallationInstance.Game.DisplayName);

        var locatorsToAdd = newLocatorIds.Except(loadout.LocatorIds).ToArray();
        var locatorsToRemove = loadout.LocatorIds.Except(newLocatorIds).ToArray();

        // No reason to change the loadout if the version is the same
        if (locatorsToAdd.Length == 0 && locatorsToRemove.Length == 0)
            return loadout;

        if (Logger.IsEnabled(LogLevel.Information))
        {
            var sCurrent = loadout.LocatorIds.Select(x => x.Value).ToArray();
            var sToAdd = locatorsToAdd.Select(x => x.Value).ToArray();
            var sToRemove = locatorsToRemove.Select(x => x.Value).ToArray();
            Logger.LogInformation("Locator IDs changed Current=`{CurrentIds}` ToAdd=`{ToAdd}` ToRemove=`{ToRemove}`", sCurrent, sToAdd, sToRemove);
        }

        using var tx = Connection.BeginTransaction();

        if (_fileHashService.TryGetVanityVersion((gameLocatorResult.Store, newLocatorIds), out var vanityVersion))
        {
            tx.Add(loadout, Loadout.GameVersion, vanityVersion);
        }
        else
        {
            tx.Add(loadout, Loadout.GameVersion, VanityVersion.DefaultValue);
            Logger.LogWarning("Found no vanity version for locator IDs `{LocatorIds}` (`{Store}`)", newLocatorIds, gameLocatorResult.Store);
        }

        foreach (var id in locatorsToRemove)
            tx.Retract(loadout, Loadout.LocatorIds, id);
        foreach (var id in locatorsToAdd)
            tx.Add(loadout, Loadout.LocatorIds, id);

        var result = await tx.Commit();
        loadout = loadout.Rebase(result.Db);

        // The store patched the game to a version the hash database doesn't know. Ask the store which files are
        // the new original files, so the patched files don't end up in External Changes.
        if (!_fileHashService.IsKnownVersion((gameLocatorResult.Store, newLocatorIds)))
            await RecordStoreUpdate(loadout.InstallationInstance, newLocatorIds);

        return loadout;
    }

    private async Task RecordStoreUpdate(GameInstallation installation, LocatorId[] newLocatorIds)
    {
        var verifier = _serviceProvider.GetServices<IStoreGameFileVerifier>().FirstOrDefault(v => v.Supports(installation));

        // Never ask the user to sign in from here: this runs in the background
        if (verifier is not null && await verifier.IsSignedIn())
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
                await verifier.VerifyAndRecord(installation, newLocatorIds, timeout.Token);
                return;
            }
            catch (Exception e)
            {
                Logger.LogWarning(e, "Failed to check the updated files of {Game} with its store", installation.Game.DisplayName);
            }
        }
        else
        {
            Logger.LogInformation("Can't ask the store of {Game} which files its update changed", installation.Game.DisplayName);
        }

        // Without the store's list, a recorded game file that changed during the update was almost certainly
        // changed by the update. Record the new content: dropping the record would make the sync delete the file,
        // and keeping the old content would make it try to put back content that isn't backed up. A file that is still
        // the way the last apply left it wasn't touched by the update: it can be a mod's, not the game's.
        var metadata = await ReindexState(installation);
        var diskState = GetDiskState(metadata);
        var isLoadoutApplied = metadata.Contains(Sdk.Games.GameInstallMetadata.LastSyncedLoadout);
        var lastApplied = ((ILoadoutSynchronizer)this)
            .GetPreviouslyAppliedDiskState(metadata)
            .ToLookup(static file => file.Path, static file => file.Part.Hash);

        using var tx = Connection.BeginTransaction();
        var changed = 0;
        foreach (var localFile in LocalGameFile.FindByGame(metadata.Db, metadata))
        {
            if (!diskState.TryGetValue(localFile.Path, out var disk))
            {
                if (isLoadoutApplied && !lastApplied.Contains(localFile.Path)) continue;

                // Removed by the update
                tx.Delete(localFile, recursive: false);
                changed++;
                continue;
            }

            if (disk.Hash == localFile.Hash || lastApplied[localFile.Path].Contains(disk.Hash)) continue;

            tx.Add(localFile, LocalGameFile.Hash, disk.Hash);
            tx.Add(localFile, LocalGameFile.Size, disk.Size);
            if (localFile.Contains(LocalGameFile.StoreSha1))
                tx.Retract(localFile, LocalGameFile.StoreSha1, LocalGameFile.StoreSha1.Get(localFile));
            if (localFile.Contains(LocalGameFile.StoreMd5))
                tx.Retract(localFile, LocalGameFile.StoreMd5, LocalGameFile.StoreMd5.Get(localFile));
            changed++;
        }

        if (changed == 0) return;
        await tx.Commit();
        Logger.LogInformation("Updated {Count} recorded original files of {Game} that its update changed or removed", changed, installation.Game.DisplayName);
    }

    /// <summary>
    /// The original files of the loadout's game version with their hashes: from the hash database and from the files
    /// recorded for a version it doesn't know.
    /// </summary>
    private Dictionary<GamePath, HashSet<Hash>> GetVersionFiles(Loadout.ReadOnly loadout)
    {
        var files = new Dictionary<GamePath, HashSet<Hash>>();
        foreach (var file in _fileHashService.GetGameFiles((loadout.Installation.Store, loadout.LocatorIds.ToArray())))
            AddVersionFile(files, file.Path, file.Hash);
        foreach (var localFile in LocalGameFile.FindByGame(loadout.Db, loadout.InstallationId))
            AddVersionFile(files, localFile.Path, localFile.Hash);
        return files;
    }

    private static void AddVersionFile(Dictionary<GamePath, HashSet<Hash>> files, GamePath path, Hash hash)
    {
        ref var hashes = ref CollectionsMarshal.GetValueRefOrAddDefault(files, path, out _);
        hashes ??= [];
        hashes.Add(hash);
    }

    /// <summary>
    /// Records that the stored contents of original files that the loadout replaces or deletes are in use. They can be
    /// in the store for another reason, such as a mod in the library with the same file, which can go away.
    /// </summary>
    private void KeepReplacedOriginalFiles(Dictionary<GamePath, SyncNode> syncTree, Loadout.ReadOnly loadout, ITransaction tx)
    {
        var kept = GameBackedUpFile.FindByGameInstall(Connection.Db, loadout.InstallationId).Select(static file => file.Hash).ToHashSet();
        foreach (var (path, hashes) in GetVersionFiles(loadout))
        {
            if (syncTree.TryGetValue(path, out var node))
            {
                if (node.SourceItemType == LoadoutSourceItemType.Game && node.HaveLoadout) continue;
                var staysOnDisk = !node.Actions.HasFlag(Actions.DeleteFromDisk) && !node.Actions.HasFlag(Actions.ExtractToDisk);
                if (staysOnDisk && hashes.Contains(node.Disk.Hash)) continue;
            }

            foreach (var hash in hashes)
            {
                if (kept.Contains(hash) || !HaveArchive(hash)) continue;
                kept.Add(hash);
                _ = new GameBackedUpFile.New(tx)
                {
                    GameInstallId = loadout.InstallationId,
                    Hash = hash,
                };
            }
        }
    }

    private async ValueTask<Loadout.ReadOnly> ReprocessOverrides(Loadout.ReadOnly loadout)
    {
        var versionFiles = GetVersionFiles(loadout);

        // Find all files in the overrides that are the game's own files. A game file with other contents, or one that
        // was deleted, is a change the user made and stays in the overrides.
        var toDelete = from grp in LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemGroup().OfTypeLoadoutOverridesGroup()
            from item in grp.AsLoadoutItemGroup().Children.OfTypeLoadoutItemWithTargetPath()
            let path = (GamePath)item.TargetPath
            where LoadoutFile.Hash.TryGetValue(item, out var hash) && versionFiles.TryGetValue(path, out var gameHashes) && gameHashes.Contains(hash)
            select item;

        // No files to process, return early
        if (!toDelete.Any())
            return loadout;

        using var tx = Connection.BeginTransaction();
        var gameMetadataId = loadout.InstallationId;

        // Delete all the matching override files
        foreach (var file in toDelete)
        {
            tx.Delete(file, recursive: false);

            // The backed up file is being 'promoted' to a game file, which needs
            // to be rooted explicitly in case the user uses a feature like 'undo'
            // to roll back a game version on a store (like Xbox/Epic) which does
            // not support downloading non-current version(s).
            if (!file.TryGetAsLoadoutFile(out var loadoutFile))
                continue;

            _ = new GameBackedUpFile.New(tx)
            {
                Hash = loadoutFile.Hash,
                GameInstallId = gameMetadataId,
            };
        }

        var result = await tx.Commit();
        return loadout.Rebase(result.Db);
    }

    /// <summary>
    /// Alternative to <see cref="RunActions"/> that ignores changes and optionally clears the last sync loadout metadata
    /// </summary>
    public async Task RunActions(Dictionary<GamePath, SyncNode> syncTree, GameInstallation gameInstallation)
    {
        await using var heldOffCleanup = await _garbageCollectorRunner.HoldOffAsync();
        using var _ = await _lock.LockAsync();
        using var tx = Connection.BeginTransaction();

        var metadata = _gameRegistry.ForceGetMetadata(gameInstallation);
        var locations = gameInstallation.Locations;

        HashSet<GamePath> foldersWithDeletedFiles = [];

        foreach (var action in ActionsInOrder)
        {
            switch (action)
            {
                case Actions.DoNothing:
                    break;

                case Actions.BackupFile:
                    await ActionBackupNewFiles(gameInstallation, metadata, syncTree);
                    break;
                
                case Actions.AdaptLoadout:
                    if (ApplicationConstants.IsDebug && syncTree.Any(n => n.Value.Actions.HasFlag(Actions.AdaptLoadout)))
                        throw new InvalidOperationException("Cannot adapt loadout when not in a loadout context");
                    break;
                
                case Actions.WriteIntrinsic:
                    if (ApplicationConstants.IsDebug && syncTree.Any(n => n.Value.Actions.HasFlag(Actions.AdaptLoadout)))
                        throw new InvalidOperationException("Cannot adapt loadout when not in a loadout context");
                    break;

                case Actions.IngestFromDisk:
                    if (ApplicationConstants.IsDebug && syncTree.Any(n => n.Value.Actions.HasFlag(Actions.IngestFromDisk)))
                        throw new InvalidOperationException("Cannot ingest files from disk when not in a loadout context");
                    break;

                case Actions.DeleteFromDisk:
                    await ActionDeleteAndExtract(syncTree, locations, tx, metadata, foldersWithDeletedFiles);
                    break;

                case Actions.ExtractToDisk:
                    // Done together with the deletes
                    break;

                case Actions.AddReifiedDelete:
                    if (ApplicationConstants.IsDebug && syncTree.Any(n => n.Value.Actions.HasFlag(Actions.AddReifiedDelete)))
                        throw new InvalidOperationException("Cannot add reified deletes when not in a loadout context");
                    break;

                case Actions.WarnOfUnableToExtract:
                    WarnOfUnableToExtract(syncTree);
                    break;

                case Actions.WarnOfConflict:
                    WarnOfConflict(syncTree);
                    break;

                default:
                    throw new InvalidOperationException($"Unknown action: {action}");
            }
        }

        if (metadata.Contains(Sdk.Games.GameInstallMetadata.LastSyncedLoadout))
        {
            tx.Retract(metadata, Sdk.Games.GameInstallMetadata.LastSyncedLoadout, (EntityId)metadata.LastSyncedLoadout);
            tx.Retract(metadata, Sdk.Games.GameInstallMetadata.LastSyncedLoadoutTransaction, (EntityId)metadata.LastSyncedLoadoutTransaction);
        }

        tx.Add(metadata, Sdk.Games.GameInstallMetadata.LastScannedDiskStateTransaction, EntityId.From(tx.ThisTxId.Value));

        var result = await tx.Commit();

        var newMetadata = metadata.Rebase(result.Db);

        // Clean up empty directories
        await CleanDirectories(foldersWithDeletedFiles, DiskStateEntry.FindByGame(newMetadata.Db, newMetadata), gameInstallation);
    }

    private void WarnOfConflict(Dictionary<GamePath, SyncNode> tree)
    {
        
        foreach (var (path, node) in tree)
        {
            if (!node.Actions.HasFlag(Actions.WarnOfConflict))
                continue;
            Logger.LogWarning("Conflict in {Path}", path);
        }
    }

    private void WarnOfUnableToExtract(Dictionary<GamePath, SyncNode> groupings)
    {
        foreach (var (path, node) in groupings)
        {
            if (!node.Actions.HasFlag(Actions.WarnOfUnableToExtract))
                continue;
            Logger.LogWarning("Unable to extract {Path}", path);
        }
    }

    private void ActionAddReifiedDelete(Dictionary<GamePath, SyncNode> groupings, Loadout.ReadOnly loadout, ITransaction tx, ref EntityId? overridesGroup)
    {
        var otherSources = new Lazy<HashSet<GamePath>>(() => FilesOutsideOverrides(loadout));

        foreach (var (path, node) in groupings)
        {
            if (!node.Actions.HasFlag(Actions.AddReifiedDelete))
                continue;
            
            overridesGroup ??= GetOrCreateOverridesGroup(tx, loadout);
            
            // If this is not a new entity, we may have a matching file in the overrides group already
            if (!overridesGroup.Value.InPartition(PartitionId.Temp))
            {
                var group = LoadoutOverridesGroup.Load(loadout.Db, overridesGroup.Value);
                var foundMatch = group.AsLoadoutItemGroup().Children
                    .OfTypeLoadoutItemWithTargetPath()
                    .TryGetFirst(p => p.TargetPath == path, out var match);

                if (foundMatch)
                {

                    // A delete of a delete does nothing
                    if (match.TryGetAsDeletedFile(out var _))
                        continue;

                    // If we found a match, we need to remove the entity itself
                    tx.Delete(match, recursive: false);

                    // A mod or the game also has this file: without a deleted file it would come back
                    if (!otherSources.Value.Contains(path)) continue;
                }
            }
                
            _ = new DeletedFile.New(tx, out var id)
            {
                Reason = "Reified delete",
                LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, id)
                {
                    TargetPath = path.ToGamePathParentTuple(loadout.Id),
                    LoadoutItem = new LoadoutItem.New(tx, id)
                    {
                        Name = path.FileName,
                        ParentId = overridesGroup.Value,
                        LoadoutId = loadout.Id,
                    },
                },
            };
        }
    }

    /// <summary>
    /// Paths of the files the loadout gets from its mods (disabled ones too) and from the game, without the overrides.
    /// </summary>
    private HashSet<GamePath> FilesOutsideOverrides(Loadout.ReadOnly loadout)
    {
        var paths = GetVersionFiles(loadout).Keys.ToHashSet();
        foreach (var item in LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemWithTargetPath())
        {
            if (LoadoutOverridesGroup.Load(loadout.Db, item.AsLoadoutItem().ParentId).IsValid()) continue;
            paths.Add(item.TargetPath);
        }

        return paths;
    }

    /// <summary>
    /// Deletes and extracts files in one step, so that either all of it happens or nothing, and records the new state of
    /// the files.
    /// </summary>
    private async Task ActionDeleteAndExtract(
        Dictionary<GamePath, SyncNode> syncTree,
        GameLocations gameLocations,
        ITransaction tx,
        GameInstallMetadataId gameMetadataId,
        HashSet<GamePath> foldersWithDeletedFiles,
        SynchronizeLoadoutJob? job = null)
    {
        var toDelete = syncTree.Where(static kv => kv.Value.Actions.HasFlag(Actions.DeleteFromDisk)).ToArray();
        var toExtract = syncTree.Where(static kv => kv.Value.Actions.HasFlag(Actions.ExtractToDisk)).ToArray();
        if (toDelete.Length == 0 && toExtract.Length == 0) return;
        Debug.Assert(toExtract.All(static kv => kv.Value.Loadout.Hash != Hash.Zero), "Loadout hash is zero, this should not happen");

        // The game or the user may have written to a file at a filtered path since the app put it there. Such a file is
        // theirs now, a save game for example: it is left alone.
        var leftAlone = syncTree
            .Where(kv => kv.Value.HaveDisk && (kv.Value.Actions & (Actions.DeleteFromDisk | Actions.ExtractToDisk)) != 0 && GamePathFilter.ShouldFilter(kv.Key))
            .Where(kv => !IsAsRecorded(ResolveOnDisk(kv.Key, gameLocations), kv.Value.Disk))
            .Select(static kv => kv.Key)
            .ToHashSet();

        Logger.LogDebug("Deleting {Deleted} files from disk and extracting {Extracted}", toDelete.Length, toExtract.Length);
        job?.SetStatus(toExtract.Length > 0 ? "Extracting files" : "Deleting files");
        var writeTimes = await Task.Run(() => GameFolderWriter.Apply(
            _nativeFileStore,
            toDelete.Where(kv => !leftAlone.Contains(kv.Key)).Select(kv => InGameFolder(kv.Key, gameLocations)),
            toExtract.Where(kv => !leftAlone.Contains(kv.Key)).Select(kv => (InGameFolder(kv.Key, gameLocations), kv.Value.Loadout.Hash.Value)),
            UpdateStatus
        ));

        foreach (var (path, node) in toDelete)
        {
            // Only delete the entry if we didn't replace it
            if (node.Actions.HasFlag(Actions.ExtractToDisk)) continue;

            // A folder of files the app doesn't know, such as save games, isn't unused
            if (!GamePathFilter.ShouldFilter(path)) foldersWithDeletedFiles.Add(path.Parent);

            var id = node.Disk.EntityId;
            tx.Retract(id, DiskStateEntry.Path, ((EntityId)gameMetadataId, path.LocationId, path.Path));
            tx.Retract(id, DiskStateEntry.Hash, node.Disk.Hash);
            tx.Retract(id, DiskStateEntry.Size, node.Disk.Size);
            tx.Retract(id, DiskStateEntry.LastModified, new DateTimeOffset(node.Disk.LastModifiedTicks, TimeSpan.Zero));
            tx.Retract(id, DiskStateEntry.Game, (EntityId)gameMetadataId);
        }

        foreach (var ((path, node), writeTime) in toExtract.Where(kv => !leftAlone.Contains(kv.Key)).Zip(writeTimes))
            RecordFile(tx, gameMetadataId, path, node, node.Loadout.Hash, node.Loadout.Size, writeTime);

        // With the old write time, so that it still counts as written to
        foreach (var (path, node) in toExtract.Where(kv => leftAlone.Contains(kv.Key)))
            RecordFile(tx, gameMetadataId, path, node, node.Loadout.Hash, node.Loadout.Size, new DateTimeOffset(node.Disk.LastModifiedTicks, TimeSpan.Zero));

        void UpdateStatus(NativeProgress progress)
        {
            var done = (int)progress.FilesDone;
            job?.SetStatus(done < toExtract.Length
                ? $"({done}/{toExtract.Length}) Extracting files"
                : $"({done - toExtract.Length}/{toDelete.Length}) Deleting files");
        }
    }

    private static bool IsAsRecorded(AbsolutePath file, SyncNodePart recorded)
    {
        if (!file.FileExists) return false;
        var info = file.FileInfo;
        return info.Size == recorded.Size && info.LastWriteTimeUtc.Ticks == recorded.LastModifiedTicks;
    }

    /// <summary>
    /// Records a file the app wrote in the disk state.
    /// </summary>
    private static void RecordFile(ITransaction tx, GameInstallMetadataId gameMetadataId, GamePath path, SyncNode node, Hash hash, Size size, DateTimeOffset lastModified)
    {
        // Reuse the old disk state entry if it exists
        if (node.HaveDisk)
        {
            var id = node.Disk.EntityId;
            tx.Add(id, DiskStateEntry.Hash, hash);
            tx.Add(id, DiskStateEntry.Size, size);
            tx.Add(id, DiskStateEntry.LastModified, lastModified);
            return;
        }

        _ = new DiskStateEntry.New(tx, tx.TempId(DiskStateEntry.EntryPartition))
        {
            Path = path.ToGamePathParentTuple(gameMetadataId),
            Hash = hash,
            Size = size,
            LastModified = lastModified,
            GameId = gameMetadataId,
        };
    }

    public record struct AddedEntry
    {
        public required LoadoutItem.New LoadoutItem { get; init; }
        public required LoadoutItemWithTargetPath.New LoadoutItemWithTargetPath { get; init; }
        public required LoadoutFile.New LoadoutFileEntry { get; init; }
    }

    private bool ActionIngestFromDisk(Dictionary<GamePath, SyncNode> syncTree, Loadout.ReadOnly loadout, ITransaction tx, ref EntityId? overridesGroupId)
    {
        overridesGroupId ??= GetOrCreateOverridesGroup(tx, loadout);
        var newGroup = true;
        LoadoutItemGroup.ReadOnly? overridesGroup = null;
        if (!overridesGroupId.Value.InPartition(PartitionId.Temp))
        {
            newGroup = false;
            overridesGroup = LoadoutItemGroup.Load(loadout.Db, overridesGroupId.Value);
        }

        var ingestedFiles = false;
        
        foreach (var (path, node) in syncTree)
        {
            if (!node.Actions.HasFlag(Actions.IngestFromDisk))
                continue;

            // If the overrides group is not new, we need to check if the file is already in the overrides group
            if (!newGroup)
            {
                var existingRecord = overridesGroup!.Value.Children
                    .OfTypeLoadoutItemWithTargetPath()
                    .FirstOrOptional(c => c.TargetPath == path);

                if (existingRecord.HasValue)
                {
                    // Update the disk entry
                    tx.Add(node.Disk.EntityId, DiskStateEntry.LastModified, new DateTimeOffset(node.Disk.LastModifiedTicks, TimeSpan.Zero));
                    
                    // Update the file entry
                    tx.Add(existingRecord.Value.Id, LoadoutFile.Hash, node.Disk.Hash);
                    tx.Add(existingRecord.Value.Id, LoadoutFile.Size, node.Disk.Size);

                    // The user put back a file they had deleted, so it is no longer a deleted file
                    if (existingRecord.Value.TryGetAsDeletedFile(out var deletedFile))
                        tx.Retract(existingRecord.Value.Id, DeletedFile.Reason, deletedFile.Reason);
                    
                    // Mark that we ingested a file
                    ingestedFiles = true;
                    
                    // Skip the rest of this process
                    continue;
                }
            }

            // Entry was added
            var id = tx.TempId();
            var loadoutItem = new LoadoutItem.New(tx, id)
            {
                ParentId = overridesGroupId.Value,
                LoadoutId = loadout.Id,
                Name = path.FileName,
            };
            var loadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, id)
            {
                LoadoutItem = loadoutItem,
                TargetPath = path.ToGamePathParentTuple(loadout.Id),
            };

            _ = new LoadoutFile.New(tx, id)
            {
                LoadoutItemWithTargetPath = loadoutItemWithTargetPath,
                Hash = node.Disk.Hash,
                Size = node.Disk.Size,
            };
            tx.Add(node.Disk.EntityId, DiskStateEntry.LastModified, new DateTimeOffset(node.Disk.LastModifiedTicks, TimeSpan.Zero));
            ingestedFiles = true;
        }

        return ingestedFiles;
    }

    /// <inheritdoc />
    public virtual async Task<Loadout.ReadOnly> Synchronize(Loadout.ReadOnly loadout, SynchronizeLoadoutJob? job = null)
    {
        // The plan relies on which files are stored, so they have to stay until its records are saved
        await using var heldOffCleanup = await _garbageCollectorRunner.HoldOffAsync();

        loadout = loadout.Rebase();
        
        // Update locator IDs before building the sync tree
        loadout = await UpdateLocatorIds(loadout);
        
        // If we are swapping loadouts, then we need to synchronize the previous loadout first to ingest
        // any changes, then we can apply the new loadout.
        if (Sdk.Games.GameInstallMetadata.LastSyncedLoadout.TryGetValue(loadout.Installation, out var lastAppliedId) && lastAppliedId != loadout.Id)
        {
            var prevLoadout = Loadout.Load(loadout.Db, lastAppliedId);
            if (prevLoadout.IsValid())
            {
                await _loadoutManager.DeactivateCurrentLoadout(loadout.InstallationInstance);
                await _loadoutManager.ActivateLoadout(loadout);
                return loadout.Rebase();
            }
        }

        job?.SetStatus("Collecting files");
        var tree = await BuildSyncTree(loadout);
        loadout = await RunActions(tree, loadout, job);

        // Move any override files that now match game files after sync
        loadout = await ReprocessOverrides(loadout);
        return loadout;
    }

    public async Task<GameInstallMetadata.ReadOnly> RescanFiles(GameInstallation gameInstallation)
    {
        // Make sure the file hashes are up to date
        await _fileHashService.GetFileHashesDb();
        return await ReindexState(gameInstallation);
    }

    /// <summary>
    /// All actions, in execution order.
    /// </summary>
    private static readonly Actions[] ActionsInOrder = Enum.GetValues<Actions>().OrderBy(a => (ushort)a).ToArray();

    /// <summary>
    /// Returns true if the given hash has been archived.
    /// </summary>
    protected bool HaveArchive(Hash hash)
    {
        return _fileStore.HaveFile(hash).Result;
    }

    /// <summary>
    /// Returns true if the loadout state doesn't match the last scanned disk state.
    /// </summary>
    public async Task<bool> ShouldSynchronize(Loadout.ReadOnly loadout, IEnumerable<PathPartPair> previousDiskState, IEnumerable<PathPartPair> lastScannedDiskState)
    {
        var syncTree = BuildSyncTree(lastScannedDiskState, previousDiskState, loadout);
        if (syncTree.Any(static n => n.Value.SourceItemType != LoadoutSourceItemType.Intrinsic && n.Value.Actions != Actions.DoNothing)) return true;

        // An intrinsic file always has an action, but only needs a sync when its contents would change
        foreach (var (path, file) in IntrinsicFiles(loadout))
        {
            if (!syncTree.TryGetValue(path, out var node) || !node.HaveDisk) return true;

            try
            {
                var contents = await GenerateIntrinsic(file, syncTree, loadout);
                if (contents.xxHash3() != node.Disk.Hash) return true;
            }
            catch (Exception e)
            {
                // The sync fails for the same reason and shows it to the user
                Logger.LogError(e, "Failed to generate {Path}", path);
                return true;
            }
        }

        return false;
    }
    
    /// <inheritdoc />
    public FileDiffTree LoadoutToDiskDiff(Loadout.ReadOnly loadout, List<PathPartPair> previousDiskState, List<PathPartPair> lastScannedDiskState)
    {
        var syncTree = BuildSyncTree(lastScannedDiskState, previousDiskState, loadout);

        List<KeyValuePair<GamePath, DiskDiffEntry>> diffs = [];

        foreach (var (path, node) in syncTree)
        {
            var syncNode = node;
            var actions = syncNode.Actions;
            DiskDiffEntry entry;
            
            if (actions.HasFlag(Actions.DoNothing))
            {
                entry = new DiskDiffEntry
                {
                    Hash = node.Loadout.Hash,
                    Size = node.Loadout.Size,
                    ChangeType = FileChangeType.None,
                    GamePath = path,
                };
                diffs.Add(KeyValuePair.Create(path, entry));
            }
            else if (actions.HasFlag(Actions.WarnOfUnableToExtract))
            {
                entry = new DiskDiffEntry
                {
                    Hash = node.Loadout.Hash,
                    Size = node.Loadout.Size,
                    ChangeType = FileChangeType.Added,
                    GamePath = path,
                };
            }
            else if (actions.HasFlag(Actions.ExtractToDisk))
            {
                entry = new DiskDiffEntry
                {
                    Hash = node.Loadout.Hash,
                    Size = node.Loadout.Size,
                    // If paired with a delete action, this is a modified file not a new one
                    ChangeType = actions.HasFlag(Actions.DeleteFromDisk) ? FileChangeType.Modified : FileChangeType.Added,
                    GamePath = path,
                };
            }
            else if (actions.HasFlag(Actions.DeleteFromDisk))
            {
                entry = new DiskDiffEntry
                {
                    Hash = node.Disk.Hash,
                    Size = node.Disk.Size,
                    ChangeType = FileChangeType.Removed,
                    GamePath = path,
                };
            }
            else if (actions.HasFlag(Actions.IngestFromDisk))
            {
                // File is already on disk and will not be changed
                entry = new DiskDiffEntry
                {
                    Hash = node.Disk.Hash,
                    Size = node.Disk.Size,
                    ChangeType = FileChangeType.None,
                    GamePath = path,
                };
            }
            else if (actions.HasFlag(Actions.AddReifiedDelete))
            {
                // File is not on disk and will not end up on disk, so don't show it
                continue;
            }
            else
            {
                // This really should become some sort of error state
                entry = new DiskDiffEntry
                {
                    Hash = Hash.Zero,
                    Size = Size.Zero,
                    ChangeType = FileChangeType.None,
                    GamePath = path,
                };
            }
            
            diffs.Add(KeyValuePair.Create(path, entry));
        }

        return FileDiffTree.Create(diffs);
    }

    /// <summary>
    /// Backs up any new files in the loadout.
    ///
    /// </summary>
    public virtual async Task ActionBackupNewFiles(GameInstallation installation, GameInstallMetadataId installMetadataId, Dictionary<GamePath, SyncNode> files)
    {
        // During ingest, new files that haven't been seen before are fed into the game's synchronizer to convert a
        // DiskStateEntry (hash, size, path) into some sort of LoadoutItem. By default, these are converted into a "LoadoutFile".
        // All Loadoutfile does, is say that this file is copied from the downloaded archives, that is, it's not generated
        // by any extension system.
        //
        // So the problem is, the ingest process has tagged all these new files as coming from the downloads, but likely
        // they've never actually been copied/compressed into the download folders. So if we need to restore them they won't exist.
        //
        // If a game wants other types of files to be backed up, they could do so with their own logic. But backing up a
        // IGeneratedFile is pointless, since when it comes time to restore that file we'll call file.Generate on it since
        // it's a generated file.

        var toBackUp = files.Where(static kv => kv.Value.Actions.HasFlag(Actions.BackupFile)).ToArray();
        if (toBackUp.Length == 0) return;
        Debug.Assert(toBackUp.All(static kv => kv.Value.HaveDisk), "Node must have a disk entry to backup");

        var backup = await Task.Run(() => GameFolderWriter.BackUp(
            _nativeFileStore,
            toBackUp.Select(kv => (InGameFolder(kv.Key, installation.Locations), kv.Value.Disk.Hash.Value, kv.Value.Disk.Size.Value)),
            MaximumBackupSize.Value
        ));

        if (backup.TooLarge)
        {
            var totalSize = Size.From(backup.TotalSize);
            var nodeSignatures = toBackUp
                .GroupBy(static kv => kv.Value.Signature)
                .Select(static group => $"  - {group.Key}: {group.Count()} files");

            Logger.LogError(
                """
                Cannot backup {FileCount} files with total size {TotalSize}, which exceeds maximum of {MaximumSize}. 
                Node signatures: 
                {Signatures}
                """,
                backup.Hashes.Length,
                totalSize,
                MaximumBackupSize,
                string.Join(Environment.NewLine, nodeSignatures)
            );
            
            throw new Exception($"Cannot backup files, total size is {totalSize}, which is larger than the maximum of {MaximumBackupSize}");
        }

        if (backup.Hashes.Length == 0) return;

        // TODO: We should only pin game files, not override files as well. The node's source item type doesn't tell them
        // apart, because the winning file is a loadout file, not a game file.
        // Pin the files to avoid garbage collection.
        using var tx = Connection.BeginTransaction();
        foreach (var hash in backup.Hashes)
        {
            _ = new GameBackedUpFile.New(tx)
            {
                GameInstallId = installMetadataId,
                Hash = Hash.From(hash),
            };
        }
        await tx.Commit();
    }

    /// <summary>
    /// Reindex the state of the game, running a transaction if changes are found
    /// </summary>
    public async Task<GameInstallMetadata.ReadOnly> ReindexState(GameInstallation installation)
    {        
        using var _ = await _lock.LockAsync();

        var metadata = _gameRegistry.ForceGetMetadata(installation);
        using var tx = Connection.BeginTransaction();

        // Index the state
        var changed = await ReindexState(metadata, installation, tx);

        if (!metadata.Contains(Sdk.Games.GameInstallMetadata.InitialDiskStateTransaction))
        {
            // No initial state, so set this transaction as the initial state
            changed = true;
            tx.Add(metadata.Id, Sdk.Games.GameInstallMetadata.InitialDiskStateTransaction, EntityId.From(TxId.Tmp.Value));
        }

        if (changed)
        {
            tx.Add(metadata, Sdk.Games.GameInstallMetadata.LastScannedDiskStateTransactionId, EntityId.From(TxId.Tmp.Value));
            await tx.Commit();
        }

        return GameInstallMetadata.Load(Connection.Db, metadata);
    }

    private FrozenDictionary<GamePath, DiskStateEntry.ReadOnly> GetDiskState(GameInstallMetadata.ReadOnly gameInstallMetadata)
    {
        var entities = DiskStateEntry.FindByGame(gameInstallMetadata.Db, gameInstallMetadata);
        var result = new Dictionary<GamePath, DiskStateEntry.ReadOnly>(capacity: entities.Count);

        foreach (var entity in entities)
        {
            GamePath gamePath = entity.Path;
            ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(result, gamePath, out var isDuplicate);
            if (isDuplicate)
            {
                Logger.LogWarning("Duplicate path in disk state: `{Path}`", gamePath);
            }

            entry = entity;
        }

        return result.ToFrozenDictionary();
    }

    /// <summary>
    /// Reindex the state of the game
    /// </summary>
    private async Task<bool> ReindexState(GameInstallMetadata.ReadOnly metadata, GameInstallation installation, ITransaction tx)
    {
        var previousState = GetDiskState(metadata);

        // An apply that was cut off must not be taken for changes the user made
        var locations = installation.Locations.GetTopLevelLocations().Select(static location => location.Value).ToArray();
        await Task.Run(() => GameFolderWriter.Recover(_nativeFileStore, locations));

        var indexGameResult = await _gameLocationsService.IndexGame(
            installation: installation,
            previousDiskState: previousState,
            filter: GamePathFilter,
            cancellationToken: CancellationToken.None
        );

        foreach (var (gamePath, result) in indexGameResult.NewFiles)
        {
            _ = new DiskStateEntry.New(tx, tx.TempId(DiskStateEntry.EntryPartition))
            {
                Path = gamePath.ToGamePathParentTuple(metadata.Id),
                Hash = result.Hash,
                Size = result.Size,
                LastModified = result.LastModified,
                GameId = metadata.Id,
            };
        }

        foreach (var (gamePath, result) in indexGameResult.ModifiedFiles)
        {
            var didFind = previousState.TryGetValue(gamePath, out var previousDiskStateEntry);
            Debug.Assert(didFind, "modified file should be in previous state");

            tx.Add(previousDiskStateEntry.Id, DiskStateEntry.Size, result.Size);
            tx.Add(previousDiskStateEntry.Id, DiskStateEntry.Hash, result.Hash);
            tx.Add(previousDiskStateEntry.Id, DiskStateEntry.LastModified, result.LastModified);
        }

        // The scan skips filtered files, so it can't tell that a mod's file at such a path is still there
        var removedFiles = indexGameResult.RemovedFiles.Where(gamePath => !IsFilteredModFile(metadata, previousState[gamePath])).ToArray();

        foreach (var gamePath in removedFiles)
        {
            var didFind = previousState.TryGetValue(gamePath, out var previousDiskStateEntry);
            Debug.Assert(didFind, "modified file should be in previous state");

            tx.Delete(previousDiskStateEntry.Id, recursive: false);
        }

        var hasChanged = indexGameResult.NewFiles.Count != 0 || indexGameResult.ModifiedFiles.Count != 0 || removedFiles.Length != 0;
        if (!hasChanged) return false;

        tx.Add(metadata.Id, GameInstallMetadata.LastScannedDiskStateTransaction, EntityId.From(TxId.Tmp.Value));
        return true;
    }

    /// <summary>
    /// Whether a mod of the applied loadout put this file at a path that <see cref="GamePathFilter"/> filters.
    /// </summary>
    private bool IsFilteredModFile(GameInstallMetadata.ReadOnly metadata, DiskStateEntry.ReadOnly entry)
    {
        GamePath path = entry.Path;
        if (!GamePathFilter.ShouldFilter(path)) return false;
        if (!metadata.Contains(Sdk.Games.GameInstallMetadata.LastSyncedLoadout)) return false;

        var appliedDb = metadata.Db.Connection.AsOf(TxId.From(metadata.LastSyncedLoadoutTransaction.Id.Value));
        return LoadoutItemWithTargetPath.FindByTargetPath(appliedDb, path.ToGamePathParentTuple(metadata.LastSyncedLoadout.Id))
            .OfTypeLoadoutFile()
            .Any(file => file.Hash == entry.Hash && !LoadoutOverridesGroup.Load(appliedDb, file.AsLoadoutItemWithTargetPath().AsLoadoutItem().ParentId).IsValid());
    }

    public async ValueTask BuildProcessRun(Loadout.ReadOnly loadout, GameInstallMetadata.ReadOnly state, CancellationToken cancellationToken)
    {
        var diskStateEntries = DiskStateEntry.FindByGame(state.Db, state);
        var tree = BuildSyncTree(DiskStateToPathPartPair(diskStateEntries), DiskStateToPathPartPair(diskStateEntries), loadout);
        await RunActions(tree, loadout);
    }

    /// <inheritdoc />
    public virtual bool IsIgnoredBackupPath(GamePath path) => false;

    /// <summary>
    /// Whether to ignore the file at the given path when indexing.
    /// </summary>
    /// <remarks>
    /// Files ignored by this method will not be included in the sync tree, except those that a mod put there. Prefer
    /// not including the path in the first place instead of using this method.
    /// </remarks>
    protected virtual IGamePathFilter GamePathFilter { get; } = Synchronizers.GamePathFilters.Empty;

    /// <summary>
    /// Gets a set of files intrinsic to this game. Such as mod order files, preference files, etc.
    /// These files will not be backed up and will not be included in the loadout directly. Instead, they are
    /// generated at sync time by calling the implementations of the files themselves. 
    /// </summary>
    public virtual Dictionary<GamePath, IIntrinsicFile> IntrinsicFiles(Loadout.ReadOnly loadout)
    {
        return new();
    }

    public async Task ResetToOriginalGameState(GameInstallation installation, LocatorId[] locatorIds)
    {
        var gameState = _fileHashService.GetGameFiles((installation.LocatorResult.Store, locatorIds));
        var metadata = await ReindexState(installation);

        var diskStateEntries = DiskStateEntry.FindByGame(metadata.Db, metadata);

        List<PathPartPair> diskState = [];

        foreach (var diskFile in diskStateEntries)
        {
            diskState.Add(new PathPartPair(diskFile.Path, new SyncNodePart
            {   
                EntityId = diskFile.Id,
                Hash = diskFile.Hash,
                Size = diskFile.Size,
                LastModifiedTicks = diskFile.LastModified.UtcTicks,
            }));
        }

        Dictionary<GamePath, LoadoutFilePart> desiredState = new();

        foreach (var gameFile in gameState)
        {
            var part = new SyncNodePart
            {
                Hash = gameFile.Hash,
                Size = gameFile.Size,
                LastModifiedTicks = 0,
            };
            desiredState.Add(gameFile.Path, new LoadoutFilePart(gameFile.Path, part, LoadoutSourceItemType.Game, default(EntityId)));
        }

        // Game files the user confirmed on a version the hash database doesn't know. Without these, a reset
        // would delete genuine game files.
        foreach (var localFile in LocalGameFile.FindByGame(metadata.Db, metadata))
        {
            GamePath path = localFile.Path;
            if (desiredState.ContainsKey(path)) continue;

            desiredState.Add(path, new LoadoutFilePart(path, new SyncNodePart
            {
                Hash = localFile.Hash,
                Size = localFile.Size,
                LastModifiedTicks = 0,
            }, LoadoutSourceItemType.Game, default(EntityId)));
        }

        // If neither the hash database nor the store confirmed this version's files, files we can't match may still
        // be genuine game files. Put back everything that was in the game folder before the app first managed it,
        // instead of deleting it.
        foreach (var (path, part) in GetUnconfirmedOriginalFiles(metadata, locatorIds))
        {
            if (desiredState.ContainsKey(path)) continue;

            desiredState.Add(path, new LoadoutFilePart(path, new SyncNodePart
            {
                Hash = part.Hash,
                Size = part.Size,
                LastModifiedTicks = 0,
            }, LoadoutSourceItemType.Game, default(EntityId)));
        }

        // Plan with the current state as both the current and the previous state. This fakes the synchronizer into
        // thinking that there are no changes on disk and we only want to do a hard reset to the desired state.
        var syncTree = PlanSyncTree(diskState, diskState, desiredState.Values.ToList());

        // Run the groupings
        await RunActions(syncTree, installation);
    }
}

#endregion
