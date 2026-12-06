using System.Text.Json;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.Library;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Abstractions.Telemetry;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.MnemonicDB.Abstractions.ValueSerializers;
using NexusMods.Native;
using NexusMods.Native.Collections;
using NexusMods.Native.Packaging;
using NexusMods.Networking.NexusWebApi;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.NexusModsApi;
using NexusMods.Sdk.Settings;
using OneOf;

namespace NexusMods.Collections.Portability;

/// <summary>
/// Options for <see cref="LoadoutImporter"/>.
/// </summary>
[PublicAPI]
public record LoadoutImportOptions
{
    /// <summary>
    /// Name of the new loadout. Defaults to the exported loadout's name.
    /// </summary>
    public string? Name { get; init; }
}

/// <summary>
/// Result of an import.
/// </summary>
[PublicAPI]
public record LoadoutImportResult(
    Loadout.ReadOnly Loadout,
    int Downloaded,
    int ReusedFromLibrary,
    int RestoredFromPackage,
    IReadOnlyList<string> Warnings)
{
    /// <summary>
    /// Nexus Mods collections that kept their link to Nexus Mods (update checks work for them).
    /// </summary>
    public int RelinkedCollections { get; init; }
}

/// <summary>
/// A mod that has to be downloaded by hand because automatic downloads need Nexus Mods Premium.
/// </summary>
[PublicAPI]
public record ManualDownload(string Name, Uri Uri);

/// <summary>
/// Thrown when some mods can't be downloaded automatically.
/// </summary>
[PublicAPI]
public class ManualDownloadsRequiredException(IReadOnlyList<ManualDownload> downloads)
    : Exception($"{downloads.Count} mod(s) need to be downloaded from Nexus Mods before this setup can be imported. Automatic downloads need Nexus Mods Premium.")
{
    /// <summary>The mods to download.</summary>
    public IReadOnlyList<ManualDownload> Downloads { get; } = downloads;
}

/// <summary>
/// Rebuilds a loadout from a file written by <see cref="LoadoutExporter"/>.
/// </summary>
[PublicAPI]
public class LoadoutImporter
{
    private const string NexusCollectionNamespace = "NexusMods.Collections.NexusCollectionLoadoutGroup";
    private static readonly string SortOrderParentEntity = SortOrder.ParentEntity.Id.Id;
    private static readonly string SortOrderTypeId = SortOrder.SortOrderTypeId.Id.Id;
    private static readonly string SortOrderItemParent = Abstractions.Games.SortOrderItem.ParentSortOrder.Id.Id;
    private static readonly string CollectionReadOnly = CollectionGroup.IsReadOnly.Id.Id;

    // Loadout values that describe the exporting machine rather than the setup; they are set fresh on import.
    private static readonly HashSet<string> LoadoutAttributesSetOnImport =
    [
        Loadout.Name.Id.Id,
        Loadout.ShortName.Id.Id,
        Loadout.Revision.Id.Id,
        Loadout.LoadoutKind.Id.Id,
        Loadout.LocatorIds.Id.Id,
        Loadout.GameVersion.Id.Id,
        Loadout.LastAppliedDateTime.Id.Id,
    ];

    private readonly ILogger _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly IConnection _connection;
    private readonly IFileStore _fileStore;
    private readonly IGameRegistry _gameRegistry;
    private readonly IFileHashesService _fileHashesService;
    private readonly TemporaryFileManager _temporaryFileManager;

    /// <summary>
    /// Constructor.
    /// </summary>
    public LoadoutImporter(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<LoadoutImporter>>();
        _connection = serviceProvider.GetRequiredService<IConnection>();
        _fileStore = serviceProvider.GetRequiredService<IFileStore>();
        _gameRegistry = serviceProvider.GetRequiredService<IGameRegistry>();
        _fileHashesService = serviceProvider.GetRequiredService<IFileHashesService>();
        _temporaryFileManager = serviceProvider.GetRequiredService<TemporaryFileManager>();
    }

    /// <summary>
    /// Reads only the manifest of a package, for showing what it contains.
    /// </summary>
    public static async Task<LoadoutPackageManifest> ReadManifest(AbsolutePath packagePath, CancellationToken cancellationToken = default)
    {
        var contents = await Task.Run(() => LoadoutPackage.ReadContents(packagePath, cancellationToken), cancellationToken);
        return LoadoutPackage.ParseManifest(contents.Manifest);
    }

    /// <summary>
    /// Finds the managed game installations the package can be imported into.
    /// </summary>
    public IReadOnlyList<GameInstallation> FindTargets(LoadoutPackageManifest manifest)
    {
        return _gameRegistry.LocateGameInstallations()
            .Where(i => i.Game.NexusModsGameId.Value == manifest.GameId)
            .Where(i => _gameRegistry.TryGetMetadata(i, out _))
            .ToArray();
    }

    /// <summary>
    /// Imports the package at <paramref name="packagePath"/> as a new loadout of <paramref name="installation"/>.
    /// The loadout is created but not applied to the game folder.
    /// </summary>
    public async Task<LoadoutImportResult> Import(
        AbsolutePath packagePath,
        GameInstallation installation,
        LoadoutImportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new LoadoutImportOptions();
        var warnings = new List<string>();

        var manifest = await ReadManifest(packagePath, cancellationToken);

        if (installation.Game.NexusModsGameId.Value != manifest.GameId)
            throw new InvalidOperationException($"This setup is for {manifest.GameName}, not {installation.Game.DisplayName}.");

        if (!_gameRegistry.TryGetMetadata(installation, out var metadata))
            throw new InvalidOperationException($"{installation.Game.DisplayName} isn't managed by the app yet. Add the game first, then import the setup.");

        // Start the game's load order manager now, so it sees the new loadout as soon as it exists.
        _ = installation.GetGame().SortOrderManager;

        // 1. Get every library item the mods were installed from.
        var (resolvedLibraryItems, embeddedToCreate, downloaded, reused) = await ResolveLibraryItems(manifest, cancellationToken);

        // 2. Put the stored file contents into the file store.
        var restored = await RestoreBlobs(packagePath, manifest, cancellationToken);

        // 3. Make sure every file of the loadout is now available.
        await CheckAllFilesAvailable(manifest, cancellationToken);

        // 4. Point Nexus Mods collections at the same revisions on this machine, so they keep their link to Nexus Mods.
        //    A collection that can't be linked is imported as an editable local collection.
        var (collectionIds, relinked) = await RelinkCollections(manifest, warnings, cancellationToken);
        foreach (var (from, to) in collectionIds) resolvedLibraryItems.TryAdd(from, to);

        // 5. Write the records.
        var loadout = await WriteRecords(manifest, metadata, installation, resolvedLibraryItems, embeddedToCreate, options, warnings);

        // 6. Report a different game version. This never blocks the import.
        if (manifest.GameVersion is not null && loadout.Contains(Loadout.GameVersion) && !string.Equals(manifest.GameVersion, loadout.GameVersion.Value, StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add($"The setup was exported from game version {manifest.GameVersion}, but this machine has {loadout.GameVersion.Value}. Saves may not load the same way.");
        }
        else if (manifest.GameVersion is not null && !loadout.Contains(Loadout.GameVersion))
        {
            warnings.Add($"The setup was exported from game version {manifest.GameVersion}; the game version on this machine is unknown.");
        }

        if (!string.Equals(manifest.Store, installation.LocatorResult.Store.Value, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"The setup was exported from the {manifest.Store} version of the game; this machine has the {installation.LocatorResult.Store.Value} version.");

        foreach (var warning in warnings) _logger.LogWarning("Import of `{Path}`: {Warning}", packagePath, warning);

        return new LoadoutImportResult(loadout, downloaded, reused, restored, warnings) { RelinkedCollections = relinked };
    }

    /// <summary>
    /// Finds this machine's records for the Nexus Mods collections in the package, downloading a collection revision
    /// from Nexus Mods when it isn't known here yet. The matching is done by the Rust library.
    /// </summary>
    /// <returns>Record ids of the exporting machine and the matching ids here, and how many collections were linked.</returns>
    private async Task<(IReadOnlyDictionary<ulong, EntityId> Ids, int Linked)> RelinkCollections(
        LoadoutPackageManifest manifest,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var exported = manifest.Collections
            .Where(c => c is { Slug: not null, Revision: not null, Link: not null })
            .Select(c => new ExportedCollectionLink(
                c.Link!.Group,
                c.Name,
                c.Slug!,
                c.Revision!.Value,
                c.Link.Collection,
                c.Link.RevisionEntity,
                c.Link.LibraryFile,
                c.Link.Downloads.Select(d => new CollectionLinkDownload(d.Entity, d.Index)).ToArray()))
            .ToArray();

        if (exported.Length == 0) return (new Dictionary<ulong, EntityId>(), 0);

        var local = new List<LocalCollectionRevision>();
        var unavailable = new Dictionary<ulong, string>();
        foreach (var revisionKey in exported.Select(c => (c.Slug, c.Revision)).Distinct())
        {
            var slug = CollectionSlug.From(revisionKey.Slug);
            var revisionNumber = RevisionNumber.From(revisionKey.Revision);

            var revision = FindRevision(_connection.Db, slug, revisionNumber);
            if (!revision.HasValue)
            {
                var problem = await TryDownloadRevision(slug, revisionNumber, cancellationToken);
                if (problem is not null)
                {
                    foreach (var collection in exported.Where(c => c.Slug == revisionKey.Slug && c.Revision == revisionKey.Revision))
                        unavailable[collection.Group] = problem;
                    continue;
                }

                revision = FindRevision(_connection.Db, slug, revisionNumber);
                if (!revision.HasValue) continue;
            }

            local.Add(ToLocalRevision(_connection.Db, revision.Value));
        }

        CollectionLinkPlan plan;
        try
        {
            plan = await Task.Run(() => NativeCollectionLink.Plan(exported, local), cancellationToken);
        }
        catch (NativeCallException e)
        {
            _logger.LogWarning(e, "Couldn't match the setup's collections with this machine");
            warnings.Add("Couldn't restore the Nexus Mods link of the setup's collections; they were imported as editable local collections.");
            return (new Dictionary<ulong, EntityId>(), 0);
        }

        foreach (var notLinked in plan.NotLinked)
        {
            var why = unavailable.TryGetValue(notLinked.Group, out var problem) ? problem : notLinked.Reason switch
            {
                CollectionNotLinkedReason.RevisionUnavailable => "its revision isn't available on this machine",
                CollectionNotLinkedReason.ArchiveMissing => "its collection file isn't in the library",
                CollectionNotLinkedReason.DownloadsDiffer => $"the revision on Nexus Mods now lists different mods ({notLinked.Missing} missing)",
                _ => "it conflicts with another collection in the setup",
            };
            warnings.Add($"The collection `{notLinked.Name}` was imported as an editable local collection without its Nexus Mods link: {why}. Update checks won't work for it.");
        }

        var ids = plan.Ids.ToDictionary(kv => kv.Key, kv => EntityId.From(kv.Value));
        return (ids, plan.Linked.Count);
    }

    /// <summary>
    /// Downloads a collection revision's file and information from Nexus Mods.
    /// </summary>
    /// <returns><c>null</c> when it worked, otherwise why it didn't, as part of a sentence.</returns>
    private async Task<string?> TryDownloadRevision(CollectionSlug slug, RevisionNumber revisionNumber, CancellationToken cancellationToken)
    {
        var loginManager = _serviceProvider.GetService<ILoginManager>();
        if (loginManager is null || !loginManager.IsLoggedIn)
            return "sign in to Nexus Mods before importing to keep the link";

        try
        {
            await _serviceProvider.GetRequiredService<CollectionDownloader>().GetOrAddRevision(slug, revisionNumber, cancellationToken);
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Couldn't download revision {Revision} of collection `{Slug}`", revisionNumber, slug);
            return $"revision {revisionNumber} couldn't be downloaded from Nexus Mods ({e.Message.TrimEnd('.')})";
        }
    }

    private static CollectionRevisionMetadata.ReadOnly? FindRevision(IDb db, CollectionSlug slug, RevisionNumber revisionNumber)
    {
        foreach (var revision in CollectionRevisionMetadata.FindByRevisionNumber(db, revisionNumber))
        {
            if (revision.Collection.Slug == slug) return revision;
        }

        return null;
    }

    private static LocalCollectionRevision ToLocalRevision(IDb db, CollectionRevisionMetadata.ReadOnly revision)
    {
        var slug = revision.Collection.Slug;
        ulong? libraryFile = null;
        foreach (var file in NexusModsCollectionLibraryFile.FindByCollectionSlug(db, slug))
        {
            if (file.CollectionRevisionNumber != revision.RevisionNumber) continue;
            libraryFile = file.Id.Value;
            break;
        }

        return new LocalCollectionRevision(
            slug.Value,
            revision.RevisionNumber.Value,
            revision.CollectionId.Value.Value,
            revision.Id.Value,
            libraryFile,
            revision.Downloads.Select(d => new CollectionLinkDownload(d.Id.Value, d.ArrayIndex)).ToArray());
    }

    private async Task<(Dictionary<ulong, EntityId> Resolved, List<PackageLibraryItem> EmbeddedToCreate, int Downloaded, int Reused)> ResolveLibraryItems(
        LoadoutPackageManifest manifest,
        CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<ulong, EntityId>();
        var embeddedToCreate = new List<PackageLibraryItem>();
        var toDownload = new List<PackageLibraryItem>();
        var reused = 0;

        foreach (var item in manifest.LibraryItems)
        {
            if (item.Hash is { } hash && TryFindLibraryFile(_connection.Db, Hash.From(hash), out var existing))
            {
                resolved[item.Id] = existing;
                reused++;
                continue;
            }

            switch (item.Source)
            {
                case PackageLibraryItemSource.NexusMods:
                    toDownload.Add(item);
                    break;
                case PackageLibraryItemSource.Embedded:
                    embeddedToCreate.Add(item);
                    break;
                default:
                    throw new InvalidDataException($"Unknown source `{item.Source}` for `{item.Name}`.");
            }
        }

        if (toDownload.Count == 0) return (resolved, embeddedToCreate, 0, reused);

        var loginManager = _serviceProvider.GetRequiredService<ILoginManager>();
        var userInfo = await loginManager.GetUserInfoAsync(cancellationToken);
        if (userInfo is null || !loginManager.IsPremium)
        {
            var mappingCache = _serviceProvider.GetRequiredService<IGameDomainToGameIdMappingCache>();
            var manual = toDownload.Select(item =>
            {
                var domain = mappingCache[NexusModsGameId.From(item.NexusGameId!.Value)];
                var uri = NexusModsUrlBuilder.GetFileDownloadUri(domain, ModId.From(item.NexusModId!.Value), FileId.From(item.NexusFileId!.Value), useNxmLink: false);
                return new ManualDownload(item.Name, uri);
            }).ToArray();
            throw new ManualDownloadsRequiredException(manual);
        }

        var nexusModsLibrary = _serviceProvider.GetRequiredService<NexusModsLibrary>();
        var libraryService = _serviceProvider.GetRequiredService<ILibraryService>();
        var maxParallel = Math.Max(1, _serviceProvider.GetRequiredService<ISettingsManager>().Get<DownloadSettings>().MaxParallelDownloads);
        var gate = new object();

        await Parallel.ForEachAsync(toDownload, new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = cancellationToken }, async (item, token) =>
        {
            await using var destination = _temporaryFileManager.CreateFile();
            var job = await nexusModsLibrary.CreateDownloadJob(
                destination,
                NexusModsGameId.From(item.NexusGameId!.Value),
                ModId.From(item.NexusModId!.Value),
                FileId.From(item.NexusFileId!.Value),
                cancellationToken: token);

            var libraryFile = await libraryService.AddDownload(job);
            if (item.Hash is { } expected && libraryFile.Hash.Value != expected)
            {
                _logger.LogWarning("Downloaded `{Name}` but its hash {Actual} differs from the exported {Expected}", item.Name, libraryFile.Hash, Hash.From(expected));
            }

            lock (gate) resolved[item.Id] = libraryFile.Id;
        });

        return (resolved, embeddedToCreate, toDownload.Count, reused);
    }

    /// <summary>
    /// Finds a top-level library file (not a file inside an archive) with the given hash.
    /// </summary>
    private static bool TryFindLibraryFile(IDb db, Hash hash, out EntityId id)
    {
        foreach (var file in LibraryFile.FindByHash(db, hash))
        {
            if (LibraryArchiveFileEntry.Load(db, file.Id).IsValid()) continue;
            if (!LibraryItem.Load(db, file.Id).IsValid()) continue;
            id = file.Id;
            return true;
        }

        id = default(EntityId);
        return false;
    }

    private async Task<int> RestoreBlobs(AbsolutePath packagePath, LoadoutPackageManifest manifest, CancellationToken cancellationToken)
    {
        var missing = new List<PackageBlob>();
        foreach (var blob in manifest.Blobs)
        {
            if (!await _fileStore.HaveFile(Hash.From(blob.Hash))) missing.Add(blob);
        }

        if (missing.Count == 0) return 0;

        // The native library extracts in parallel and checks every file against its hash.
        await using var folder = _temporaryFileManager.CreateFolder();
        try
        {
            await Task.Run(() => NativePackage.Extract(
                packagePath.ToNativeSeparators(packagePath.FileSystem.OS),
                missing.Select(b => b.Hash),
                folder.Path.ToNativeSeparators(folder.Path.FileSystem.OS),
                cancellationToken: cancellationToken), cancellationToken);
        }
        catch (NativeCallException e)
        {
            throw new InvalidDataException(LoadoutPackage.Sentence(e.Message), e);
        }

        var entries = missing
            .Select(blob => new ArchivedFileEntry(
                new NativeFileStreamFactory(folder.Path.Combine(NativePackage.Hex(blob.Hash))),
                Hash.From(blob.Hash),
                Size.From(blob.Size)))
            .ToArray();

        await _fileStore.BackupFiles(entries, deduplicate: true, cancellationToken);
        return missing.Count;
    }

    private async Task CheckAllFilesAvailable(LoadoutPackageManifest manifest, CancellationToken cancellationToken)
    {
        var hashAttribute = manifest.Attributes.FindIndex(a => a.Name == LoadoutFile.Hash.Id.Id);
        if (hashAttribute < 0) return;

        var hashes = manifest.Entities
            .SelectMany(e => e.Datoms)
            .Where(d => d.A == hashAttribute && d.V.Length == sizeof(ulong))
            .Select(d => Hash.From(BitConverter.ToUInt64(d.V)))
            .Distinct()
            .ToArray();

        var missing = 0;
        foreach (var hash in hashes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await _fileStore.HaveFile(hash)) missing++;
        }

        if (missing > 0)
            throw new InvalidOperationException($"{missing} file(s) of this setup are still missing after downloading. Nothing was imported.");
    }

    private async Task<Loadout.ReadOnly> WriteRecords(
        LoadoutPackageManifest manifest,
        GameInstallMetadata.ReadOnly metadata,
        GameInstallation installation,
        Dictionary<ulong, EntityId> resolvedLibraryItems,
        List<PackageLibraryItem> embeddedToCreate,
        LoadoutImportOptions options,
        List<string> warnings)
    {
        var db = _connection.Db;
        var attributeIds = MapAttributes(manifest, db.AttributeCache, warnings);

        // Load orders are written in a second step: their owner is stored as a plain number, which the
        // database can't point at a record that is created in the same step.
        var sortOrderParentIndex = manifest.Attributes.FindIndex(a => a.Name == SortOrderParentEntity);
        var sortOrderItemParentIndex = manifest.Attributes.FindIndex(a => a.Name == SortOrderItemParent);
        var sortOrders = manifest.Entities.Where(e => e.Datoms.Any(d => d.A == sortOrderParentIndex)).ToList();
        var sortOrderIds = sortOrders.Select(e => e.Id).ToHashSet();
        var sortOrderItems = manifest.Entities.Where(e => e.Datoms.Any(d => d.A == sortOrderItemParentIndex)).ToList();
        var sortOrderItemIds = sortOrderItems.Select(e => e.Id).ToHashSet();

        var entities = manifest.Entities.Where(e => !sortOrderIds.Contains(e.Id) && !sortOrderItemIds.Contains(e.Id)).ToList();
        foreach (var item in embeddedToCreate) entities.AddRange(item.Entities ?? []);

        // Records outside the package that the package points to.
        var external = new Dictionary<ulong, EntityId>(resolvedLibraryItems)
        {
            [manifest.InstallationEntity] = metadata.Id,
        };

        // Step 1: the loadout, its mods and files, conflict rules, and restored library items.
        Dictionary<ulong, EntityId> realIds;
        EntityId loadoutId;
        using (var tx = _connection.BeginTransaction())
        {
            var newIds = new Dictionary<ulong, EntityId>();
            foreach (var entity in entities) newIds[entity.Id] = tx.TempId();

            foreach (var entity in entities)
            {
                WriteEntity(tx, manifest, attributeIds, entity, newIds[entity.Id], Resolve,
                    skip: name => entity.Id == manifest.LoadoutEntity && LoadoutAttributesSetOnImport.Contains(name));
            }

            // Values that belong to this machine.
            var loadoutNewId = newIds[manifest.LoadoutEntity];
            var locatorIds = installation.LocatorResult.LocatorIds.Distinct().ToArray();
            var existingShortNames = Loadout.All(db)
                .Where(l => l.IsVisible() && l.InstallationId.Value == metadata.Id)
                .Select(l => l.ShortName)
                .ToArray();

            tx.Add(loadoutNewId, Loadout.Name, options.Name ?? manifest.LoadoutName);
            tx.Add(loadoutNewId, Loadout.ShortName, LoadoutNameProvider.GetNewShortName(existingShortNames));
            tx.Add(loadoutNewId, Loadout.Revision, 0UL);
            tx.Add(loadoutNewId, Loadout.LoadoutKind, LoadoutKind.Default);
            foreach (var locatorId in locatorIds) tx.Add(loadoutNewId, Loadout.LocatorIds, locatorId);
            if (_fileHashesService.TryGetVanityVersion(new LocatorIdsWithGameStore(installation.LocatorResult.Store, locatorIds), out var version))
                tx.Add(loadoutNewId, Loadout.GameVersion, version);

            var result = await tx.Commit();
            realIds = newIds.ToDictionary(kv => kv.Key, kv => result[kv.Value]);
            loadoutId = realIds[manifest.LoadoutEntity];

            EntityId? Resolve(ulong id) => newIds.TryGetValue(id, out var mapped) ? mapped : external.TryGetValue(id, out mapped) ? mapped : null;
        }

        // Step 2: load orders, through the game's load order manager, which also keeps them up to date
        // in the background. It may already have made an empty load order for the new loadout or a
        // collection in it; GetOrCreateSortOrderFor returns that one.
        if (sortOrders.Count > 0)
            await WriteLoadOrders(manifest, installation, attributeIds, sortOrders, sortOrderItems, realIds, external, LoadoutId.From(loadoutId), warnings);

        return Loadout.Load(_connection.Db, loadoutId);
    }

    private async Task WriteLoadOrders(
        LoadoutPackageManifest manifest,
        GameInstallation installation,
        AttributeId?[] attributeIds,
        List<PackageEntity> sortOrders,
        List<PackageEntity> sortOrderItems,
        Dictionary<ulong, EntityId> realIds,
        Dictionary<ulong, EntityId> external,
        LoadoutId loadoutId,
        List<string> warnings)
    {
        var varieties = installation.GetGame().SortOrderManager.GetSortOrderVarieties();
        var parentIndex = manifest.Attributes.FindIndex(a => a.Name == SortOrderParentEntity);
        var typeIndex = manifest.Attributes.FindIndex(a => a.Name == SortOrderTypeId);
        var itemParentIndex = manifest.Attributes.FindIndex(a => a.Name == SortOrderItemParent);

        foreach (var sortOrder in sortOrders)
        {
            var typeDatom = sortOrder.Datoms.FirstOrDefault(d => d.A == typeIndex);
            var parentDatom = sortOrder.Datoms.First(d => d.A == parentIndex);
            if (typeDatom is null || typeDatom.V.Length != 16 || parentDatom.V.Length != 16) continue;

            var typeId = new Guid(typeDatom.V);
            var variety = varieties.FirstOrDefault(v => v.SortOrderVarietyId.Value == typeId);
            if (variety is null)
            {
                warnings.Add($"Skipped a load order of type {typeId}: this version of the app doesn't support it.");
                continue;
            }

            // The owner is stored as the record id in the low 64 bits and the kind (0 = loadout, 1 = collection) above it.
            var ownerId = BitConverter.ToUInt64(parentDatom.V, 0);
            var ownerKind = BitConverter.ToUInt64(parentDatom.V, 8);
            if (!realIds.TryGetValue(ownerId, out var owner)) continue;
            OneOf<LoadoutId, CollectionGroupId> parent = ownerKind == 0
                ? LoadoutId.From(owner)
                : CollectionGroupId.From(owner);

            // The load order manager makes a load order for every new loadout and collection on its own.
            // Wait briefly for it, so there is only ever one load order per owner.
            var found = variety.GetSortOrderIdFor(parent);
            for (var wait = 0; wait < 50 && !found.HasValue; wait++)
            {
                await Task.Delay(100);
                found = variety.GetSortOrderIdFor(parent);
            }

            var sortOrderId = found.HasValue ? found.Value : await variety.GetOrCreateSortOrderFor(loadoutId, parent);
            var items = sortOrderItems.Where(e => e.Datoms.Any(d => d.A == itemParentIndex && BitConverter.ToUInt64(d.V) == sortOrder.Id)).ToList();

            // The load order manager may be updating the same load order right now. Write only if nobody
            // changed it since we looked, and try again otherwise.
            for (var attempt = 0; ; attempt++)
            {
                var db = _connection.Db;
                var lastChange = LastChange(db, sortOrderId);

                using var tx = _connection.BeginTransaction();
                foreach (var existing in db.Datoms(Abstractions.Games.SortOrderItem.ParentSortOrder, sortOrderId))
                    tx.Delete(existing.E, recursive: false);

                var newIds = items.ToDictionary(e => e.Id, _ => tx.TempId());
                foreach (var item in items)
                    WriteEntity(tx, manifest, attributeIds, item, newIds[item.Id], Resolve, skip: static _ => false);

                tx.Add(sortOrderId.Value, lastChange, (_, txDb, id, expected) =>
                {
                    if (LastChange(txDb, SortOrderId.From(id)) != expected)
                        throw new InvalidOperationException("The load order changed while it was being imported.");
                });

                try
                {
                    await tx.Commit();
                    break;
                }
                catch (InvalidOperationException) when (attempt < 5)
                {
                    _logger.LogDebug("Load order {SortOrderId} changed during import, retrying", sortOrderId);
                }

                EntityId? Resolve(ulong id)
                {
                    if (id == sortOrder.Id) return sortOrderId.Value;
                    if (newIds.TryGetValue(id, out var mapped)) return mapped;
                    if (realIds.TryGetValue(id, out mapped)) return mapped;
                    if (external.TryGetValue(id, out mapped)) return mapped;
                    return null;
                }
            }

            // Bring the order up to date with the loadout, keeping the imported order.
            await variety.ReconcileSortOrder(sortOrderId);

            // If the load order manager raced us and made a second load order for the same owner, remove it.
            var duplicates = SortOrder.FindByParentEntity(_connection.Db, parent)
                .Where(x => x.SortOrderTypeId == typeId && x.Id != sortOrderId.Value)
                .ToArray();
            foreach (var duplicate in duplicates)
                await variety.DeleteSortOrder(duplicate.SortOrderId);
        }
    }

    /// <summary>
    /// The last transaction that changed a load order or any of its items.
    /// </summary>
    private static TxId LastChange(IDb db, SortOrderId sortOrderId)
    {
        var last = db.Get(sortOrderId).Max(datom => datom.T);
        foreach (var item in db.Datoms(Abstractions.Games.SortOrderItem.ParentSortOrder, sortOrderId))
        {
            var itemLast = db.Get(item.E).Max(datom => datom.T);
            if (itemLast > last) last = itemLast;
        }

        return last;
    }

    private static AttributeId?[] MapAttributes(LoadoutPackageManifest manifest, AttributeCache cache, List<string> warnings)
    {
        var attributeIds = new AttributeId?[manifest.Attributes.Count];
        for (var i = 0; i < manifest.Attributes.Count; i++)
        {
            var attribute = manifest.Attributes[i];
            if (!cache.TryGetAttributeId(Symbol.Intern(attribute.Name), out var attributeId))
            {
                warnings.Add($"Skipped `{attribute.Name}`: this version of the app doesn't know it.");
                continue;
            }

            if ((byte)cache.GetValueTag(attributeId) != attribute.Tag)
            {
                warnings.Add($"Skipped `{attribute.Name}`: its type changed between app versions.");
                continue;
            }

            attributeIds[i] = attributeId;
        }

        return attributeIds;
    }

    /// <summary>
    /// Writes one exported record as <paramref name="newId"/>, pointing every id it holds at the
    /// matching record on this machine.
    /// </summary>
    private static void WriteEntity(
        ITransaction tx,
        LoadoutPackageManifest manifest,
        AttributeId?[] attributeIds,
        PackageEntity entity,
        EntityId newId,
        Func<ulong, EntityId?> resolve,
        Func<string, bool> skip)
    {
        // Kinds of record (attribute namespaces) that point at something that doesn't exist here are
        // dropped from this record, e.g. the link from a collection to its Nexus Mods page.
        var droppedNamespaces = new HashSet<string>();
        foreach (var datom in entity.Datoms)
        {
            if (attributeIds[datom.A] is null) continue;
            var attribute = manifest.Attributes[datom.A];
            var unresolved = false;
            RemapValue(attribute, datom.V, buffer: null, id =>
            {
                if (resolve(id.Value) is null) unresolved = true;
                return id;
            });
            if (unresolved) droppedNamespaces.Add(NamespaceOf(attribute.Name));
        }

        var wasNexusCollection = droppedNamespaces.Contains(NexusCollectionNamespace);
        var buffer = new byte[256];

        foreach (var datom in entity.Datoms)
        {
            if (attributeIds[datom.A] is not { } attributeId) continue;
            var attribute = manifest.Attributes[datom.A];
            if (droppedNamespaces.Contains(NamespaceOf(attribute.Name))) continue;
            if (skip(attribute.Name)) continue;
            if (wasNexusCollection && attribute.Name == CollectionReadOnly) continue;

            if (buffer.Length < datom.V.Length) buffer = new byte[datom.V.Length];
            datom.V.CopyTo(buffer, 0);
            RemapValue(attribute, datom.V, buffer, id => resolve(id.Value) ?? id);

            tx.Add(newId, attributeId, (ValueTag)attribute.Tag, buffer.AsSpan(0, datom.V.Length), isRetract: false);
        }

        // A Nexus Mods collection becomes a local collection you can edit, since its link to Nexus Mods doesn't travel.
        if (wasNexusCollection) tx.Add(newId, CollectionGroup.IsReadOnly, false);
    }

    private static byte[] RawValue(IDb db, EntityId id, IAttribute attribute)
    {
        var attributeId = db.AttributeCache.GetAttributeId(attribute.Id);
        foreach (var datom in db.Get(id))
        {
            if (datom.A == attributeId) return datom.ValueSpan.ToArray();
        }

        return [];
    }

    /// <summary>
    /// Calls <paramref name="remap"/> for every record id stored in a value, and writes the
    /// returned ids into <paramref name="buffer"/> when it isn't null.
    /// </summary>
    private static void RemapValue(PackageAttribute attribute, byte[] value, byte[]? buffer, Func<EntityId, EntityId> remap)
    {
        // The parent of a load order is stored as a number (record id + kind), not as a reference.
        if (attribute.Name == SortOrderParentEntity && value.Length == 16)
        {
            var low = BitConverter.ToUInt64(value, 0);
            var mapped = remap(EntityId.From(low));
            if (buffer is not null) BitConverter.TryWriteBytes(buffer.AsSpan(0, 8), mapped.Value);
            return;
        }

        var target = buffer is not null ? buffer.AsSpan(0, value.Length) : value.ToArray().AsSpan();
        ((ValueTag)attribute.Tag).Remap(target, remap);
    }

    private static string NamespaceOf(string attributeName)
    {
        var slash = attributeName.LastIndexOf('/');
        return slash < 0 ? attributeName : attributeName[..slash];
    }
}
