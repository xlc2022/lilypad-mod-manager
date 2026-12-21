using System.Collections.Frozen;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.Games.FileHashes.Models;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Hashing.xxHash3;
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
/// Rescans game folders. The disk work (listing, sizes, times, hashing) is done by the Rust library; there is no .NET
/// fallback, so a failure of the library is reported instead of being hidden.
/// </summary>
internal class GameLocationsService : IGameLocationsService
{
    private readonly ILogger _logger;
    private readonly IFileHashesService _fileHashesService;

    public GameLocationsService(IServiceProvider serviceProvider)
    {
        _logger = serviceProvider.GetRequiredService<ILogger<GameLocationsService>>();
        _fileHashesService = serviceProvider.GetRequiredService<IFileHashesService>();
    }

    public async Task<IndexGameResult> IndexGame(
        GameInstallation installation,
        FrozenDictionary<GamePath, DiskStateEntry.ReadOnly> previousDiskState,
        IGamePathFilter filter,
        CancellationToken outerToken = default)
    {
        var topLevel = installation.Locations.GetTopLevelLocations().ToArray();
        return await Task.Run(() => IndexGameNative(installation, topLevel, previousDiskState, filter, outerToken), outerToken);
    }

    /// <summary>
    /// Rescan using the Rust library for the disk work (listing, sizes, times, hashing). Unchanged size and time means
    /// unchanged file, and the file hash database is used (via the minimal hash) before reading a whole file.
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
            roots.Add(new FingerprintRoot(name, RealDisk.PathOf(path)));
        }

        var listing = NativeFileIndexer.List(roots, cancellationToken);

        // Without its folder (an unmounted drive, a moved game) every file would look like the user deleted it.
        if (listing.MissingRoots.Contains(LocationId.Game.ToString()))
            throw new DirectoryNotFoundException($"The folder of {installation.Game.DisplayName} doesn't exist: `{rootPaths[LocationId.Game.ToString()]}`");

        var unreadable = new List<AbsolutePath>();
        foreach (var error in listing.Errors)
        {
            _logger.LogWarning("Couldn't read `{Path}` in {Root} while indexing: {Reason}", error.Path, error.Root, error.Reason);
            unreadable.Add(rootPaths[error.Root].Combine(RelativePath.FromUnsanitizedInput(error.Path)));
        }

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

        // A file that couldn't be read is still there: keep what the last scan knew about it.
        var removedFiles = previousDiskState.Keys
            .Except(seenPaths)
            .Where(gamePath =>
            {
                if (unreadable.Count == 0) return true;
                var file = installation.Locations.ToAbsolutePath(gamePath);
                return !unreadable.Any(path => file == path || file.InFolder(path));
            })
            .ToFrozenSet();

        return new IndexGameResult(
            NewFiles: newFiles.ToFrozenDictionary(),
            ModifiedFiles: modifiedFiles.ToFrozenDictionary(),
            RemovedFiles: removedFiles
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

    private static string NativePath(AbsolutePath path) => RealDisk.PathOf(path);
}
