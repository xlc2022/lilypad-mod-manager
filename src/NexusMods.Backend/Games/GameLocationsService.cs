using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.IO.Hashing;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.Games.FileHashes.Models;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Hashing.xxHash3;
using NexusMods.Hashing.xxHash3.Paths;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Native;
using NexusMods.Native.Fingerprint;
using NexusMods.Native.Indexing;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Hashes;
using NexusMods.Native.FileSystems;

namespace NexusMods.Backend.Games;

/// <summary>
/// Which code reads the game folder during a rescan.
/// </summary>
internal enum GameIndexer
{
    /// <summary>The Rust library (default). Falls back to <see cref="Managed"/> if it fails.</summary>
    Native,

    /// <summary>The original .NET code.</summary>
    Managed,
}

internal class GameLocationsService : IGameLocationsService
{
    /// <summary>
    /// Set this environment variable to <c>1</c> to rescan game folders with the original .NET code instead of the
    /// Rust library.
    /// </summary>
    internal const string ManagedIndexingVariable = "LILYPAD_MANAGED_INDEXING";

    private readonly ILogger _logger;
    private readonly IFileHashesService _fileHashesService;
    private readonly GameIndexer _indexer;

    public GameLocationsService(IServiceProvider serviceProvider)
        : this(serviceProvider, Environment.GetEnvironmentVariable(ManagedIndexingVariable) == "1" ? GameIndexer.Managed : GameIndexer.Native) { }

    internal GameLocationsService(IServiceProvider serviceProvider, GameIndexer indexer)
    {
        _logger = serviceProvider.GetRequiredService<ILogger<GameLocationsService>>();
        _fileHashesService = serviceProvider.GetRequiredService<IFileHashesService>();
        _indexer = indexer;
    }

    public async Task<IndexGameResult> IndexGame(
        GameInstallation installation,
        FrozenDictionary<GamePath, DiskStateEntry.ReadOnly> previousDiskState,
        IGamePathFilter filter,
        CancellationToken outerToken = default)
    {
        var topLevel = installation.Locations.GetTopLevelLocations().ToArray();
        if (_indexer == GameIndexer.Native && CanIndexNatively(topLevel))
        {
            try
            {
                return await Task.Run(() => IndexGameNative(installation, topLevel, previousDiskState, filter, outerToken), outerToken);
            }
            catch (Exception e) when (e is NativeCallException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                _logger.LogWarning(e, "Native game indexing failed; falling back to the .NET indexer");
            }
        }

        return await IndexGameManaged(installation, previousDiskState, filter, outerToken);
    }

    /// <summary>
    /// Rescan using the Rust library for the disk work (listing, sizes, times, hashing). The decisions are the same as
    /// <see cref="IndexGameManaged"/>: unchanged size and time means unchanged file, and the file hash database is
    /// used (via the minimal hash) before reading a whole file.
    /// </summary>
    internal IndexGameResult IndexGameNative(
        GameInstallation installation,
        KeyValuePair<LocationId, AbsolutePath>[] topLevel,
        FrozenDictionary<GamePath, DiskStateEntry.ReadOnly> previousDiskState,
        IGamePathFilter filter,
        CancellationToken cancellationToken)
    {
        var rootPaths = new Dictionary<string, AbsolutePath>(StringComparer.Ordinal);
        var roots = new List<FingerprintRoot>();
        foreach (var (locationId, path) in topLevel)
        {
            var name = locationId.ToString();
            if (!rootPaths.TryAdd(name, path)) continue;
            roots.Add(new FingerprintRoot(name, path.ToNativeSeparators(path.FileSystem.OS)));
        }

        var listing = NativeFileIndexer.List(roots, cancellationToken);
        foreach (var error in listing.Errors)
            _logger.LogWarning("Couldn't read `{Path}` in {Root} while indexing: {Reason}", error.Path, error.Root, error.Reason);

        var seenPaths = new HashSet<GamePath>();
        var toHash = new List<(GamePath GamePath, AbsolutePath File, IndexedFile Info, bool IsNew)>();
        foreach (var info in listing.Files)
        {
            var file = rootPaths[info.Root].Combine(RelativePath.FromUnsanitizedInput(info.Path));
            var gamePath = installation.Locations.ToGamePath(file);
            if (filter.ShouldFilter(gamePath)) continue;
            if (!seenPaths.Add(gamePath)) continue;

            if (previousDiskState.TryGetValue(gamePath, out var previous))
            {
                var changed = info.Modified != previous.LastModified || Size.From(info.Size) != previous.Size;
                if (changed) toHash.Add((gamePath, file, info, IsNew: false));
            }
            else
            {
                toHash.Add((gamePath, file, info, IsNew: true));
            }
        }

        var hashes = HashNative(toHash.Select(x => (x.GamePath, x.File, x.Info.Size)).ToArray(), cancellationToken);

        var newFiles = new Dictionary<GamePath, IndexFileResult>();
        var modifiedFiles = new Dictionary<GamePath, IndexFileResult>();
        for (var i = 0; i < toHash.Count; i++)
        {
            if (hashes[i] is not { } hash) continue;
            var (gamePath, _, info, isNew) = toHash[i];
            var result = new IndexFileResult(gamePath, hash, Size.From(info.Size), info.Modified);
            if (isNew) newFiles[gamePath] = result;
            else modifiedFiles[gamePath] = result;
        }

        return new IndexGameResult(
            NewFiles: newFiles.ToFrozenDictionary(),
            ModifiedFiles: modifiedFiles.ToFrozenDictionary(),
            RemovedFiles: previousDiskState.Keys.Except(seenPaths).ToFrozenSet()
        );
    }

    /// <summary>
    /// Hashes files with the Rust library. Files the hash database knows by path are checked with the minimal hash
    /// first; only the rest are read in full. A file that can't be read gets <c>null</c>.
    /// </summary>
    private Hash?[] HashNative((GamePath GamePath, AbsolutePath File, ulong Size)[] files, CancellationToken cancellationToken)
    {
        var results = new Hash?[files.Length];
        var hashesDb = _fileHashesService.Current;

        // 1. Files the hash database knows: compare minimal hashes.
        var known = new List<(int Index, PathHashRelation.ReadOnly[] Relations)>();
        for (var i = 0; i < files.Length; i++)
        {
            var relations = PathHashRelation.FindByPath(hashesDb, files[i].GamePath.Path);
            if (relations.Count > 0) known.Add((i, relations.ToArray()));
        }

        if (known.Count > 0)
        {
            var minimal = NativeFileIndexer.HashFiles(
                known.Select(k => NativePath(files[k.Index].File)).ToArray(), NativeHashMode.Minimal, out _, cancellationToken: cancellationToken);

            for (var k = 0; k < known.Count; k++)
            {
                if (minimal[k] is not { } minimalValue) continue;
                var (index, relations) = known[k];
                var minimalHash = Hash.From(minimalValue);

                var foundHash = Optional<Hash>.None;
                var ambiguous = false;
                foreach (var relation in relations)
                {
                    var existingHashes = relation.Hash;
                    if (existingHashes.Size.Value != files[index].Size) continue;
                    if (existingHashes.MinimalHash != minimalHash) continue;

                    if (!foundHash.HasValue)
                    {
                        foundHash = existingHashes.XxHash3;
                        continue;
                    }

                    if (existingHashes.XxHash3 != foundHash) ambiguous = true;
                }

                if (foundHash.HasValue && !ambiguous) results[index] = foundHash.Value;
            }
        }

        // 2. Everything else: hash the whole file.
        var remaining = Enumerable.Range(0, files.Length).Where(i => results[i] is null).ToArray();
        if (remaining.Length > 0)
        {
            var full = NativeFileIndexer.HashFiles(
                remaining.Select(i => NativePath(files[i].File)).ToArray(), NativeHashMode.Full, out var errors, cancellationToken: cancellationToken);

            for (var r = 0; r < remaining.Length; r++)
            {
                if (full[r] is { } value)
                    results[remaining[r]] = Hash.From(value);
                else
                    _logger.LogWarning("Exception indexing file `{Path}`: {Reason}", files[remaining[r]].File, errors[r]);
            }
        }

        return results;
    }

    /// <summary>
    /// The Rust library reads paths as they are on disk. Paths from another file system (in-memory test file systems,
    /// or a Wine prefix overlay that maps <c>C:/...</c> to a folder) mean something else to it, so those games are
    /// indexed by the .NET code.
    /// </summary>
    internal static bool CanIndexNatively(IEnumerable<KeyValuePair<LocationId, AbsolutePath>> locations)
        => locations.All(kv => RealDisk.Is(kv.Value.FileSystem));

    private static string NativePath(AbsolutePath path) => path.ToNativeSeparators(path.FileSystem.OS);

    /// <summary>
    /// The original .NET rescan.
    /// </summary>
    internal async Task<IndexGameResult> IndexGameManaged(
        GameInstallation installation,
        FrozenDictionary<GamePath, DiskStateEntry.ReadOnly> previousDiskState,
        IGamePathFilter filter,
        CancellationToken outerToken = default)
    {
        var topLevelLocations = installation.Locations.GetTopLevelLocations();
        var enumerable = topLevelLocations.Where(kv => kv.Value.DirectoryExists()).SelectMany(kv => kv.Value.EnumerateFiles()).ToAsyncEnumerable();

        var seenPaths = new ConcurrentDictionary<GamePath, bool>();
        var newFiles = new ConcurrentDictionary<GamePath, IndexFileResult>();
        var modifiedFiles = new ConcurrentDictionary<GamePath, IndexFileResult>();

        await Parallel.ForEachAsync(enumerable, cancellationToken: outerToken, async (file, token) =>
        {
            try
            {
                var gamePath = installation.Locations.ToGamePath(file);
                if (filter.ShouldFilter(gamePath)) return;
                if (!seenPaths.TryAdd(gamePath, true)) return;

                if (previousDiskState.TryGetValue(gamePath, out var previousDiskStateEntry))
                {
                    if (HasFileChanged(file, previousDiskStateEntry))
                    {
                        var indexFileResult = await IndexFile(file, gamePath, token);
                        modifiedFiles[gamePath] = indexFileResult;
                    }
                }
                else
                {
                    var indexFileResult = await IndexFile(file, gamePath, token);
                    newFiles[gamePath] = indexFileResult;
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Exception indexing file `{Path}`", file);
            }
        });

        var removedFiles = previousDiskState.Keys.Except(seenPaths.Keys).ToFrozenSet();
        var result = new IndexGameResult(
            NewFiles: newFiles.ToFrozenDictionary(),
            ModifiedFiles: modifiedFiles.ToFrozenDictionary(),
            RemovedFiles: removedFiles
        );

        return result;
    }

    private static bool HasFileChanged(AbsolutePath file, DiskStateEntry.ReadOnly previousState)
    {
        var fileInfo= file.FileInfo;
        var currentLastModified = new DateTimeOffset(fileInfo.LastWriteTimeUtc);
        var currentSize = fileInfo.Size;

        return currentLastModified != previousState.LastModified || currentSize != previousState.Size;
    }

    private async ValueTask<IndexFileResult> IndexFile(
        AbsolutePath file,
        GamePath gamePath,
        CancellationToken cancellationToken)
    {
        var fileInfo= file.FileInfo;
        var currentLastModified = new DateTimeOffset(fileInfo.LastWriteTimeUtc);
        var currentSize = fileInfo.Size;

        var newHash = await HashFile(file, gamePath, cancellationToken);
        return new IndexFileResult(gamePath, newHash, currentSize, currentLastModified);
    }

    private async ValueTask<Hash> HashFile(AbsolutePath file, GamePath gamePath, CancellationToken cancellationToken)
    {
        var existingHash = await GetExistingHash(hashesDb: _fileHashesService.Current, file, gamePath, cancellationToken);
        if (existingHash.HasValue) return existingHash.Value;

        _logger.LogDebug("Didn't find matching hash data for file `{Path}`, falling back to a full hash", file);
        var hash = await file.XxHash3Async(token: cancellationToken);
        return hash;
    }

    private static async ValueTask<Optional<Hash>> GetExistingHash(IDb hashesDb, AbsolutePath file, GamePath gamePath, CancellationToken cancellationToken)
    {
        var pathHashRelations = PathHashRelation.FindByPath(hashesDb, gamePath.Path);
        if (pathHashRelations.Count == 0) return Optional<Hash>.None;

        var minimalHash = await GetMinimalHash(file, cancellationToken);

        var foundHash = Optional<Hash>.None;
        foreach (var pathHashRelation in pathHashRelations)
        {
            var existingHashes = pathHashRelation.Hash;
            if (existingHashes.Size != file.FileInfo.Size) continue;
            if (existingHashes.MinimalHash != minimalHash) continue;

            if (!foundHash.HasValue)
            {
                foundHash = existingHashes.XxHash3;
                continue;
            }

            if (existingHashes.XxHash3 != foundHash) return Optional<Hash>.None;
        }

        return foundHash;
    }

    private static async ValueTask<Hash> GetMinimalHash(AbsolutePath file, CancellationToken cancellationToken)
    {
        await using var fileStream = file.Read();
        return await MinimalHash.HashAsync<Hash, XxHash3, Xx3Hasher>(fileStream, cancellationToken: cancellationToken);
    }
}
