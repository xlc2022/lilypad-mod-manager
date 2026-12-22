using System.Text.Json;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers.Conflicts;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.MnemonicDB.Abstractions.ValueSerializers;
using NexusMods.Native;
using NexusMods.Native.FileSystems;
using NexusMods.Native.Fingerprint;
using NexusMods.Native.Packaging;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Collections.Portability;

/// <summary>
/// Options for <see cref="LoadoutExporter"/>.
/// </summary>
[PublicAPI]
public record LoadoutExportOptions
{
    /// <summary>
    /// Store every mod in the package, including mods that could be downloaded again from Nexus Mods.
    /// The package is much larger, but importing it needs no downloads.
    /// </summary>
    public bool EmbedAllFiles { get; init; }

    /// <summary>
    /// Store the same-setup fingerprint of the game folder, when the loadout is the one applied to it, so another
    /// machine can check that it runs the same files. Scanning reads every file that changed since the app last
    /// looked at the game folder.
    /// </summary>
    public bool IncludeFingerprint { get; init; } = true;
}

/// <summary>
/// Summary of an export.
/// </summary>
[PublicAPI]
public record LoadoutExportResult(
    AbsolutePath Path,
    int ModCount,
    int FileCount,
    int DownloadCount,
    int EmbeddedBlobCount,
    Size EmbeddedSize,
    string? Fingerprint = null);

/// <summary>
/// Writes a loadout to a single portable file. See <see cref="LoadoutPackage"/>.
/// </summary>
[PublicAPI]
public class LoadoutExporter
{
    private readonly ILogger _logger;
    private readonly IFileStore _fileStore;
    private readonly SetupFingerprintService _fingerprintService;
    private readonly TemporaryFileManager _temporaryFileManager;

    /// <summary>
    /// Constructor.
    /// </summary>
    public LoadoutExporter(IServiceProvider serviceProvider)
    {
        _logger = serviceProvider.GetRequiredService<ILogger<LoadoutExporter>>();
        _fileStore = serviceProvider.GetRequiredService<IFileStore>();
        _fingerprintService = serviceProvider.GetRequiredService<SetupFingerprintService>();
        _temporaryFileManager = serviceProvider.GetRequiredService<TemporaryFileManager>();
    }

    private static string? ReadGameVersion(Loadout.ReadOnly loadout)
    {
        if (loadout.Game is not IHaveInstalledGameVersion versionReader)
            return loadout.Contains(Loadout.GameVersion) ? loadout.GameVersion.Value : null;

        const string message = "Couldn't read the installed game version. Repair the game installation before exporting a setup file.";
        var registry = loadout.Db.Connection.ServiceProvider.GetRequiredService<IGameRegistry>();
        if (!registry.TryGetGameInstallation(loadout, out var installation))
            throw new InvalidOperationException(message);

        try
        {
            return versionReader.ReadInstalledGameVersion(installation);
        }
        catch (NativeCallException e)
        {
            throw new InvalidOperationException(message, e);
        }
    }

    /// <summary>
    /// Exports <paramref name="loadout"/> to <paramref name="destination"/>.
    /// </summary>
    public async Task<LoadoutExportResult> Export(
        Loadout.ReadOnly loadout,
        AbsolutePath destination,
        LoadoutExportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new LoadoutExportOptions();
        var db = loadout.Db;
        var gameVersion = ReadGameVersion(loadout);

        // 1. Every record that belongs to the loadout.
        var loadoutEntityIds = CollectLoadoutEntities(db, loadout);

        // 2. Library items the mods were installed from.
        var libraryItemIds = new HashSet<EntityId>();
        foreach (var id in loadoutEntityIds)
        {
            var linked = LibraryLinkedLoadoutItem.Load(db, id);
            if (linked.IsValid()) libraryItemIds.Add(linked.LibraryItemId);
        }

        var attributes = new AttributeTable(db.AttributeCache);
        var relatedRecords = new RelatedRecords(db, attributes);
        var libraryItems = new List<PackageLibraryItem>();
        var hashesFromDownloads = new HashSet<Hash>();
        var embeddedLibraryHashes = new HashSet<Hash>();

        foreach (var libraryItemId in libraryItemIds.OrderBy(x => x.Value))
        {
            var item = LibraryItem.Load(db, libraryItemId);
            var file = LibraryFile.Load(db, libraryItemId);
            var nexusItem = NexusModsLibraryItem.Load(db, libraryItemId);

            if (!options.EmbedAllFiles && nexusItem.IsValid() && file.IsValid())
            {
                libraryItems.Add(new PackageLibraryItem
                {
                    Id = libraryItemId.Value,
                    Name = item.Name,
                    Source = PackageLibraryItemSource.NexusMods,
                    Hash = file.Hash.Value,
                    Size = file.Size.Value,
                    NexusGameId = nexusItem.FileMetadata.Uid.GameId.Value,
                    NexusModId = nexusItem.ModPageMetadata.Uid.ModId.Value,
                    NexusFileId = nexusItem.FileMetadata.Uid.FileId.Value,
                });

                foreach (var hash in LeafHashes(db, libraryItemId))
                    hashesFromDownloads.Add(hash);
                continue;
            }

            // Not downloadable: store the item's records and the contents of every file in it.
            var subtree = CollectLibrarySubtree(db, libraryItemId);
            foreach (var hash in LeafHashes(db, libraryItemId))
                embeddedLibraryHashes.Add(hash);

            // Archives inside the item are stored too, unless it was added by a version that didn't do that yet.
            foreach (var id in subtree)
            {
                if (id == libraryItemId || !LibraryArchive.Load(db, id).IsValid()) continue;
                var hash = LibraryFile.Load(db, id).Hash;
                if (await _fileStore.HaveFile(hash)) embeddedLibraryHashes.Add(hash);
            }

            if (nexusItem.IsValid()) relatedRecords.AddFile(nexusItem.FileMetadata);

            libraryItems.Add(new PackageLibraryItem
            {
                Id = libraryItemId.Value,
                Name = item.IsValid() ? item.Name : "Unknown",
                Source = PackageLibraryItemSource.Embedded,
                Hash = file.IsValid() ? file.Hash.Value : null,
                Size = file.IsValid() ? file.Size.Value : null,
                Entities = subtree.Select(id => ToPackageEntity(db, id, attributes)).ToList(),
            });
        }

        // 3. The loadout's own records.
        var entities = loadoutEntityIds.Select(id => ToPackageEntity(db, id, attributes)).ToList();

        // 4. Files whose contents must travel in the package.
        var blobHashes = new HashSet<Hash>(embeddedLibraryHashes);
        var fileCount = 0;
        foreach (var id in loadoutEntityIds)
        {
            var loadoutFile = LoadoutFile.Load(db, id);
            if (!loadoutFile.IsValid()) continue;
            fileCount++;
            if (!hashesFromDownloads.Contains(loadoutFile.Hash)) blobHashes.Add(loadoutFile.Hash);
        }

        var missing = new List<Hash>();
        foreach (var hash in blobHashes)
        {
            if (!await _fileStore.HaveFile(hash)) missing.Add(hash);
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Can't export: {missing.Count} file(s) in this loadout aren't in the app's file store " +
                $"(first: {missing[0]}). Synchronize the loadout and try again.");
        }

        // 5. Information about the Nexus Mods collections in the loadout.
        var collections = new List<PackageCollection>();
        foreach (var id in loadoutEntityIds)
        {
            var collectionGroup = CollectionGroup.Load(db, id);
            if (!collectionGroup.IsValid()) continue;

            var nexusCollection = NexusCollectionLoadoutGroup.Load(db, id);
            if (nexusCollection.IsValid())
            {
                var link = new PackageCollectionLink(
                    Group: id.Value,
                    Collection: nexusCollection.CollectionId.Value.Value,
                    RevisionEntity: nexusCollection.RevisionId.Value.Value,
                    LibraryFile: nexusCollection.LibraryFileId.Value.Value,
                    Downloads: nexusCollection.Revision.Downloads
                        .Select(d => new PackageCollectionDownload(d.Id.Value, d.ArrayIndex))
                        .OrderBy(d => d.Index)
                        .ToList());

                collections.Add(new PackageCollection(
                    collectionGroup.AsLoadoutItemGroup().AsLoadoutItem().Name,
                    nexusCollection.Collection.Slug.Value,
                    nexusCollection.Revision.RevisionNumber.Value,
                    link));
            }
            else
            {
                collections.Add(new PackageCollection(collectionGroup.AsLoadoutItemGroup().AsLoadoutItem().Name, Slug: null, Revision: null));

                // A collection shared from the app stays linked to its page, so sharing it again adds a revision to it
                var managedCollection = ManagedCollectionLoadoutGroup.Load(db, id);
                if (managedCollection.IsValid()) relatedRecords.AddCollection(managedCollection.Collection);
            }
        }

        var manifest = new LoadoutPackageManifest
        {
            FormatVersion = LoadoutPackage.CurrentFormatVersion,
            CreatedBy = $"Lilypad Mod Manager {ApplicationConstants.Version}",
            CreatedAt = DateTimeOffset.UtcNow,
            LoadoutName = loadout.Name,
            GameId = loadout.Installation.GameId.Value,
            GameName = loadout.Installation.Name,
            Store = loadout.Installation.Store.Value,
            GameVersion = gameVersion,
            LocatorIds = loadout.LocatorIds.Select(x => x.Value).ToArray(),
            LoadoutEntity = loadout.Id.Value,
            InstallationEntity = loadout.InstallationId.Value.Value,
            Attributes = attributes.Entries,
            Entities = entities,
            LibraryItems = libraryItems,
            Blobs = [],
            Collections = collections,
            RelatedRecords = relatedRecords.Entries,
        };

        // 6. Same-setup fingerprint of the game folder. Only meaningful when the folder shows this loadout.
        //    A failure here never stops the export.
        FingerprintManifest? fingerprint = null;
        if (options.IncludeFingerprint && SetupFingerprintService.IsApplied(loadout))
        {
            try
            {
                fingerprint = await _fingerprintService.ScanGameFolder(loadout, cancellationToken: cancellationToken);
                manifest = manifest with { Fingerprint = fingerprint.Fingerprint };
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogWarning(e, "Couldn't compute the setup fingerprint; exporting without it");
            }
        }

        // 7. Write the package with the native library. It needs each stored file on disk, so copy them out of the
        //    file store into a temporary folder first. The library checks every file against its hash and only
        //    creates the package once it is complete.
        var embeddedSize = Size.Zero;
        var blobs = new List<PackageBlob>();
        await using (var folder = _temporaryFileManager.CreateFolder())
        {
            var sources = blobHashes
                .OrderBy(h => h.Value)
                .Select(hash => (Hash: hash, Path: folder.Path.Combine(NativePackage.Hex(hash.Value))))
                .ToArray();
            if (sources.Length > 0)
                await _fileStore.ExtractFiles(sources.Select(s => (s.Hash, s.Path)), cancellationToken);

            foreach (var (hash, path) in sources)
            {
                var size = path.FileInfo.Size;
                embeddedSize += size;
                blobs.Add(new PackageBlob(hash.Value, size.Value));
            }

            manifest = manifest with { Blobs = blobs };
            var manifestJson = JsonSerializer.Serialize(manifest, LoadoutPackage.JsonOptions);
            var fingerprintJson = fingerprint is null ? null : JsonSerializer.Serialize(fingerprint, SetupFingerprint.JsonOptions);

            await Task.Run(() => NativePackage.Write(
                RealDisk.PathOf(destination),
                manifestJson,
                fingerprintJson,
                sources.Select(s => (s.Hash.Value, RealDisk.PathOf(s.Path))),
                cancellationToken: cancellationToken), cancellationToken);
        }

        var modCount = loadoutEntityIds.Count(id => LibraryLinkedLoadoutItem.Load(db, id).IsValid());
        var downloads = libraryItems.Count(x => x.Source == PackageLibraryItemSource.NexusMods);

        _logger.LogInformation(
            "Exported loadout `{Name}` to `{Path}`: {Mods} mods, {Files} files, {Downloads} downloads, {Blobs} stored files ({Size})",
            loadout.Name, destination, modCount, fileCount, downloads, blobs.Count, embeddedSize);

        return new LoadoutExportResult(destination, modCount, fileCount, downloads, blobs.Count, embeddedSize, fingerprint?.Fingerprint);
    }

    /// <summary>
    /// The loadout, its items, its conflict rules and its load orders.
    /// </summary>
    internal static List<EntityId> CollectLoadoutEntities(IDb db, Loadout.ReadOnly loadout)
    {
        var result = new List<EntityId> { loadout.Id };
        result.AddRange(LoadoutItem.FindByLoadout(db, loadout).Select(x => x.Id));
        result.AddRange(LoadoutItemGroupPriority.FindByLoadout(db, loadout).Select(x => x.Id));

        foreach (var sortOrder in SortOrder.FindByLoadout(db, loadout))
        {
            result.Add(sortOrder.Id);
            result.AddRange(Abstractions.Games.SortOrderItem.FindByParentSortOrder(db, sortOrder).Select(x => x.Id));
        }

        return result.Distinct().ToList();
    }

    /// <summary>
    /// A library item and, if it is an archive, every file inside it (recursively).
    /// </summary>
    internal static List<EntityId> CollectLibrarySubtree(IDb db, EntityId root)
    {
        var result = new List<EntityId>();
        var stack = new Stack<EntityId>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            result.Add(id);
            var archive = LibraryArchive.Load(db, id);
            if (!archive.IsValid()) continue;
            foreach (var child in archive.Children) stack.Push(child.Id);
        }

        return result;
    }

    /// <summary>
    /// Hashes of the files (not archives) in a library item, which are the contents kept in the file store.
    /// </summary>
    internal static IEnumerable<Hash> LeafHashes(IDb db, EntityId root)
    {
        foreach (var id in CollectLibrarySubtree(db, root))
        {
            var file = LibraryFile.Load(db, id);
            if (!file.IsValid()) continue;
            if (LibraryArchive.Load(db, id).IsValid()) continue;
            yield return file.Hash;
        }
    }

    private static PackageEntity ToPackageEntity(IDb db, EntityId id, AttributeTable attributes, IReadOnlySet<Symbol>? leftOut = null)
    {
        var datoms = new List<PackageDatom>();
        foreach (var datom in db.Get(id))
        {
            if (leftOut is not null && leftOut.Contains(db.AttributeCache.GetSymbol(datom.A))) continue;
            var index = attributes.IndexOf(datom.A, datom.Prefix.ValueTag);
            datoms.Add(new PackageDatom(index, datom.ValueSpan.ToArray()));
        }

        return new PackageEntity(id.Value, datoms);
    }

    /// <summary>
    /// Collects <see cref="LoadoutPackageManifest.RelatedRecords"/>, each with the records it points to itself.
    /// </summary>
    private sealed class RelatedRecords(IDb db, AttributeTable attributes)
    {
        // Values that only mean something on this machine: downloaded pictures, and when the app last fetched the list
        // of a mod page's files (which aren't in the package, so the importing machine has to fetch it).
        private static readonly HashSet<Symbol> LeftOut =
        [
            NexusModsModPageMetadata.ThumbnailResource.Id,
            NexusModsModPageMetadata.DataUpdatedAt.Id,
            CollectionMetadata.TileImageResource.Id,
            CollectionMetadata.BackgroundImageResource.Id,
            User.AvatarResource.Id,
        ];

        private readonly HashSet<EntityId> _added = [];

        public List<PackageRelatedRecord> Entries { get; } = [];

        public void AddFile(NexusModsFileMetadata.ReadOnly file)
        {
            Add(PackageRelatedRecordKind.NexusModsModPage, file.ModPage.Uid.AsUlong, file.ModPageId);
            Add(PackageRelatedRecordKind.NexusModsFile, file.Uid.AsUlong, file.Id);
        }

        public void AddCollection(CollectionMetadata.ReadOnly collection)
        {
            Add(PackageRelatedRecordKind.User, collection.Author.NexusId, collection.AuthorId);
            if (collection.Contains(CollectionMetadata.Category))
                Add(PackageRelatedRecordKind.CollectionCategory, collection.Category.NexusId, collection.CategoryId);
            Add(PackageRelatedRecordKind.Collection, collection.CollectionId.Value, collection.Id);
        }

        private void Add(PackageRelatedRecordKind kind, ulong key, EntityId id)
        {
            if (_added.Add(id)) Entries.Add(new PackageRelatedRecord(kind, key, ToPackageEntity(db, id, attributes, LeftOut)));
        }
    }

    private sealed class AttributeTable(AttributeCache cache)
    {
        private readonly Dictionary<AttributeId, int> _indexes = new();

        public List<PackageAttribute> Entries { get; } = [];

        public int IndexOf(AttributeId attributeId, ValueTag tag)
        {
            if (_indexes.TryGetValue(attributeId, out var index)) return index;

            index = Entries.Count;
            Entries.Add(new PackageAttribute(cache.GetSymbol(attributeId).Id, (byte)tag));
            _indexes[attributeId] = index;
            return index;
        }
    }
}
