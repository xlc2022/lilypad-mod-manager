using System.IO.Compression;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.Games.FileHashes.Models;
using NexusMods.Sdk.Hashes;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Storage;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.NexusModsApi;

namespace NexusMods.StandardGameLocators.TestHelpers;

public class StubbedFileHasherService : IFileHashesService
{
    /// <summary>
    /// Locator ID of a store version the stubbed hash database doesn't know. Numeric, so it also works as a Steam
    /// manifest ID.
    /// </summary>
    public static readonly LocatorId UnknownVersionLocatorId = LocatorId.From("900000001");

    /// <summary>
    /// A second unknown store version, for a store update from <see cref="UnknownVersionLocatorId"/>.
    /// </summary>
    public static readonly LocatorId UnknownUpdatedVersionLocatorId = LocatorId.From("900000002");

    private static bool IsUnknownVersion(LocatorId id) => id == UnknownVersionLocatorId || id == UnknownUpdatedVersionLocatorId;

    private sealed record HashDatabase(IDb Db, IReadOnlyDictionary<LocatorId, EntityId[]> VersionFiles);

    private readonly IServiceProvider _provider;
    private readonly IFileStore _fileStore;
    private readonly TemporaryFileManager _temporaryFileManager;
    private readonly Lazy<Task<IDb>> _initialization;
    private volatile HashDatabase? _current;

    public StubbedFileHasherService(IServiceProvider provider, IFileStore fileStore, TemporaryFileManager temporaryFileManager)
    {
        _provider = provider;
        _fileStore = fileStore;
        _temporaryFileManager = temporaryFileManager;
        _initialization = new Lazy<Task<IDb>>(SetupDb);
    }

    private async Task<IDb> SetupDb()
    {
        var settings = DatomStoreSettings.InMemory;
        var datomStore = new DatomStore(_provider.GetRequiredService<ILogger<DatomStore>>(), settings);
        var connection = new Connection(_provider.GetRequiredService<ILogger<Connection>>(), datomStore, _provider, [], prefix: "hashes", queryEngine: _provider.GetRequiredService<IQueryEngine>());
        var versionFiles = new Dictionary<LocatorId, EntityId[]>();
        var db = connection.Db;

        foreach (var file in new[] {"StubbedGameState.zip", "StubbedGameState_game_v2.zip"})
        {
            var stateFile = FileSystem.Shared.GetKnownPath(KnownPath.EntryDirectory) / "Resources" / file;
            using var zipArchive = new ZipArchive(stateFile.Read());

            using var tx = connection.BeginTransaction();

            List<ArchivedFileEntry> archiveFiles = [];
            List<EntityId> pathIds = [];
            
            foreach (var entry in zipArchive.Entries)
            {
                if (!entry.FullName.StartsWith("game"))
                    continue;

                var relativePath = RelativePath.FromUnsanitizedInput(string.Join("/", RelativePath.FromUnsanitizedInput(entry.FullName).Parts.Skip(1)));
                var gamePath = new GamePath(LocationId.Game, entry.FullName);
                
                if (entry.Length == 0)
                    continue;

                await using var stream = entry.Open();
                var memoryStream = new MemoryStream();
                await stream.CopyToAsync(memoryStream);

                var hashResult = await MultiHasher.HashStream(memoryStream);

                memoryStream.Position = 0;
                archiveFiles.Add(new ArchivedFileEntry(new MemoryStreamFactory(RelativePath.FromUnsanitizedInput(entry.FullName), memoryStream), hashResult.XxHash3, hashResult.Size));

                var relation = new HashRelation.New(tx)
                {
                    MinimalHash = hashResult.MinimalHash,
                    XxHash3 = hashResult.XxHash3,
                    Sha1 = hashResult.Sha1,
                    XxHash64 = hashResult.XxHash64,
                    Md5 = hashResult.Md5,
                    Size = hashResult.Size,
                    Crc32 = hashResult.Crc32,
                };
                

                var path = new PathHashRelation.New(tx)
                {
                    Path = relativePath,
                    HashId = relation,
                };
                pathIds.Add(path.Id);
            }

            await _fileStore.BackupFiles(archiveFiles);
            var results = await tx.Commit();

            versionFiles[LocatorId.From(file)] = pathIds.Select(id => results[id]).ToArray();
            db = results.Db;
        }

        // Publish the snapshot and its version index together, after both imports commit.
        _current = new HashDatabase(db, versionFiles);
        return db;
    }

    public Task CheckForUpdate(bool forceUpdate = false)
    {
        return Task.CompletedTask;
    }

    public IEnumerable<VanityVersion> GetKnownVanityVersions(NexusModsGameId nexusModsGameId)
    {
        return [VanityVersion.From("1.0.Stubbed"), VanityVersion.From("1.1.Stubbed")];
    }

    public ValueTask<IDb> GetFileHashesDb() => new(_initialization.Value);

    public IEnumerable<GameFileRecord> GetGameFiles(LocatorIdsWithGameStore locatorIdsWithGameStore)
    {
        var (_, locatorIds) = locatorIdsWithGameStore;

        // A folder the user added that names no store has no ids, and no list of original files
        if (locatorIds.Length == 0) yield break;

        var current = _current;
        if (current is null) yield break;

        var firstLocatorId = locatorIds.First();
        if (!current.VersionFiles.TryGetValue(firstLocatorId, out var fileIds))
        {
            if (firstLocatorId == "3976631895")
                fileIds = current.VersionFiles[LocatorId.From("StubbedGameState.zip")];
        }

        if (fileIds is null)
            yield break;

        foreach (var fileId in fileIds)
        {
            var file = PathHashRelation.Load(current.Db, fileId);
            yield return new GameFileRecord
            {
                Path = new GamePath(LocationId.Game, file.Path),
                Size = file.Hash.Size,
                MinimalHash = file.Hash.MinimalHash,
                Hash = file.Hash.XxHash3,
            };
        }
    }

    public IDb Current => _current?.Db!;

    public bool IsKnownVersion(LocatorIdsWithGameStore locatorIdsWithGameStore)
    {
        var (_, locatorIds) = locatorIdsWithGameStore;
        if (locatorIds.Length == 0) return false;
        var versionFiles = _current?.VersionFiles;
        return locatorIds.All(id => versionFiles?.ContainsKey(id) == true || id == "3976631895");
    }

    public bool TryGetVanityVersion(LocatorIdsWithGameStore locatorIdsWithGameStore, out VanityVersion version)
    {
        var (_, locatorIds) = locatorIdsWithGameStore;

        if (locatorIds.Length == 0)
        {
            version = VanityVersion.DefaultValue;
            return false;
        }

        var locatorId = locatorIds.First();
        if (locatorId == "StubbedGameState.zip")
        {
            version = VanityVersion.From("1.0.Stubbed");
            return true;
        }

        if (locatorId == "StubbedGameState_game_v2.zip")
        {
            version = VanityVersion.From("1.1.Stubbed");
            return true;
        }

        // The stubbed Steam tests use this unit as the locator metadata
        if (locatorId == "3976631895")
        {
            version = VanityVersion.From("1.0.Stubbed");
            return true;
        }

        // A store version released after the hash database was built
        if (IsUnknownVersion(locatorId))
        {
            version = VanityVersion.DefaultValue;
            return false;
        }

        throw new NotSupportedException($"Unknown locator metadata: {locatorId}");
    }

    public LocatorId[] GetLocatorIdsForVersionDefinition(GameStore gameStore, VersionDefinition.ReadOnly versionDefinition) => [];

    public bool TryGetLocatorIdsForVanityVersion(GameStore gameStore, VanityVersion version, out LocatorId[] commonIds)
    {
        switch (version.Value)
        {
            case "1.0.Stubbed":
                commonIds = [LocatorId.From("StubbedGameState.zip")];
                return true;
            case "1.1.Stubbed":
                commonIds = [LocatorId.From("StubbedGameState_game_v2.zip")];
                return true;
            default:
                commonIds = [];
                return false;
        }
    }

    public Optional<VersionData> SuggestVersionData(GameInstallation gameInstallation, IEnumerable<(GamePath Path, Hash Hash)> files)
    {
        var current = _current;
        if (current is null) return default;

        var filesSet = files.ToHashSet();

        List<(VersionData VersionData, int Matches)> versionMatches = [];
        foreach (var versionDefinition in current.VersionFiles)
        {
            var (locatorIds , _) = versionDefinition;
            var matchingCount = GetGameFiles((gameInstallation.LocatorResult.Store, [locatorIds]))
                .Count(file => filesSet.Contains((file.Path, file.Hash)));

            if (!TryGetVanityVersion((gameInstallation.LocatorResult.Store, [locatorIds]), out var version))
            {
                throw new Exception("Failed to suggest a game version");
            }
            
            versionMatches.Add((new VersionData([locatorIds], version), matchingCount));
        }

        return versionMatches
            .OrderByDescending(t => t.Matches)
            .Select(t => t.VersionData)
            .FirstOrOptional(_ => true);
    }
}
