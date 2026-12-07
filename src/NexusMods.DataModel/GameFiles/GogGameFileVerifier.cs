using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.GOG;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Native.FileSystems;
using NexusMods.Native.Gog;
using NexusMods.Native.Indexing;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Hashes;

namespace NexusMods.DataModel.GameFiles;

/// <summary>
/// Where <see cref="GogGameFileVerifier"/> gets GOG's file list of a build. Replaced in tests.
/// </summary>
public interface IGogFileListSource
{
    /// <summary>
    /// The files of build <paramref name="buildId"/> of product <paramref name="productId"/> and its installed DLCs.
    /// </summary>
    Task<GogFileList> GetFileList(ulong productId, ulong buildId, ulong[] dlcProductIds, CancellationToken cancellationToken);
}

/// <summary>
/// Gets GOG file lists through the Rust library (<c>native/lilypad_core/src/gog_files.rs</c>), using the shared GOG
/// sign-in only when GOG asks for one.
/// </summary>
internal class NativeGogFileListSource(IFileSystem fileSystem) : IGogFileListSource
{
    private readonly string _folder = (fileSystem.GetKnownPath(KnownPath.LocalApplicationDataDirectory) / "LilypadModManager" / "gog").ToString();

    public Task<GogFileList> GetFileList(ulong productId, ulong buildId, ulong[] dlcProductIds, CancellationToken cancellationToken)
        => Task.Run(() => NativeGog.FileList(_folder, productId, buildId, dlcProductIds, cancellationToken), cancellationToken);
}

/// <summary>
/// GOG wants a sign-in before it lists the files of this build.
/// </summary>
public class StoreSignInRequiredException(string message) : Exception(message);

/// <summary>
/// Checks a GOG game folder against the file list of the installed build, as GOG lists it.
/// </summary>
/// <remarks>
/// GOG lists the path, size and MD5 of every file; for most games anyone can read the list, so no sign-in is needed.
/// A file counts as an original game file when its size and MD5 match. MD5s confirmed before are stored, so a later
/// check only reads files whose content changed. The installed build id is the first locator id; the others are
/// installed DLCs.
/// </remarks>
internal class GogGameFileVerifier : IStoreGameFileVerifier
{
    private readonly ILogger _logger;
    private readonly IConnection _connection;
    private readonly IFileHashesService _fileHashesService;
    private readonly IGogFileListSource _fileLists;
    private readonly IGogAccount? _account;
    private readonly IServiceProvider _serviceProvider;

    public GogGameFileVerifier(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<GogGameFileVerifier>>();
        _connection = serviceProvider.GetRequiredService<IConnection>();
        _fileHashesService = serviceProvider.GetRequiredService<IFileHashesService>();
        _fileLists = serviceProvider.GetService<IGogFileListSource>() ?? new NativeGogFileListSource(serviceProvider.GetRequiredService<IFileSystem>());
        _account = serviceProvider.GetService<IGogAccount>();
    }

    public bool Supports(GameInstallation installation)
    {
        return installation.LocatorResult.Store == GameStore.GOG &&
               ulong.TryParse(installation.LocatorResult.StoreIdentifier, out _) &&
               installation.LocatorResult.LocatorIds.Length > 0 &&
               ulong.TryParse(installation.LocatorResult.LocatorIds[0].Value, out _);
    }

    /// <summary>
    /// GOG's file lists are public for most games, so a check needs nothing from the user. When GOG does want a
    /// sign-in, <see cref="VerifyAndRecord"/> throws <see cref="StoreSignInRequiredException"/>.
    /// </summary>
    public ValueTask<bool> IsSignedIn() => ValueTask.FromResult(true);

    public async Task<StoreGameFileVerification> VerifyAndRecord(GameInstallation installation, LocatorId[]? locatorIds = null, CancellationToken cancellationToken = default)
    {
        if (!Supports(installation)) throw new NotSupportedException($"Can't ask GOG for the files of {installation.Game.DisplayName}");
        locatorIds ??= installation.LocatorResult.LocatorIds.ToArray();
        if (locatorIds.Length == 0 || !ulong.TryParse(locatorIds[0].Value, out var buildId))
            throw new InvalidOperationException($"No GOG build id for {installation.Game.DisplayName}");

        var productId = ulong.Parse(installation.LocatorResult.StoreIdentifier);
        var dlcIds = locatorIds.Skip(1)
            .Select(id => ulong.TryParse(id.Value, out var parsed) ? parsed : 0UL)
            .Where(id => id != 0)
            .Distinct()
            .ToArray();

        var list = await _fileLists.GetFileList(productId, buildId, dlcIds, cancellationToken);
        if (list.SignInRejected) _account?.MarkRejected();
        if (list.NeedsSignIn)
            throw new StoreSignInRequiredException($"GOG wants you to sign in before it lists the files of {installation.Game.DisplayName}.");

        var storeFiles = new Dictionary<GamePath, (ulong Size, Md5Value[] Md5s)>();
        foreach (var file in list.Files)
        {
            var md5s = file.Md5s.Select(md5 => Md5Value.FromHex(md5)).ToArray();
            if (md5s.Length == 0) continue;
            storeFiles[new GamePath(LocationId.Game, RelativePath.FromUnsanitizedInput(file.Path))] = (file.Size, md5s);
        }

        // Make sure the disk state is current, as GOG may just have patched the game. This can run before the
        // first loadout exists, so manage the installation first.
        await _serviceProvider.GetRequiredService<ILoadoutManager>().ManageInstallation(installation);
        var synchronizer = installation.GetGame().Synchronizer;
        var metadata = await synchronizer.ReindexState(installation);

        var diskState = DiskStateEntry.FindByGame(metadata.Db, metadata)
            .ToDictionary(entry => (GamePath)entry.Path);
        var previous = LocalGameFile.FindByGame(metadata.Db, metadata)
            .ToDictionary(file => (GamePath)file.Path);

        var matching = new ConcurrentDictionary<GamePath, (Hash Hash, Size Size, Md5Value Md5)>();
        var different = 0;
        var toRead = new List<(GamePath Path, DiskStateEntry.ReadOnly Disk, Md5Value[] Md5s)>();

        foreach (var (path, storeFile) in storeFiles)
        {
            // Confirmed before with the same content: no need to read it again. This also keeps a game file that a
            // mod replaced on disk, so it can be put back when the mod is removed.
            if (previous.TryGetValue(path, out var known) &&
                LocalGameFile.StoreMd5.TryGetValue(known, out var knownMd5) &&
                storeFile.Md5s.Contains(knownMd5))
            {
                matching[path] = (known.Hash, known.Size, knownMd5);
                if (diskState.TryGetValue(path, out var unchanged) && unchanged.Hash != known.Hash) different++;
                continue;
            }

            if (!diskState.TryGetValue(path, out var disk)) continue;
            if (disk.Size.Value != storeFile.Size)
            {
                different++;
                continue;
            }

            toRead.Add((path, disk, storeFile.Md5s));
        }

        var readMd5s = await HashFiles(installation, toRead.Select(item => item.Path).ToArray(), cancellationToken);
        for (var i = 0; i < toRead.Count; i++)
        {
            var item = toRead[i];
            if (readMd5s[i] is { } md5 && item.Md5s.Contains(md5))
                matching[item.Path] = (item.Disk.Hash, item.Disk.Size, md5);
            else
                different++;
        }

        // Files the hash database already knows don't need a record
        var knownToDatabase = _fileHashesService
            .GetGameFiles((installation.LocatorResult.Store, locatorIds))
            .Select(file => file.Path)
            .ToHashSet();

        using var tx = _connection.BeginTransaction();

        // Earlier records stay unless the store confirms something else for the path, or the file is gone and the
        // store doesn't list it any more. Dropping a record of a file that is still on disk would make the next
        // sync delete the file, which is worse than keeping a file that may not be original.
        foreach (var (path, existing) in previous)
        {
            var keep = !matching.ContainsKey(path) && (storeFiles.ContainsKey(path) || diskState.ContainsKey(path));
            if (!keep) tx.Delete(existing, recursive: false);
        }

        foreach (var (path, (hash, size, md5)) in matching)
        {
            if (knownToDatabase.Contains(path)) continue;
            _ = new LocalGameFile.New(tx)
            {
                Path = path.ToGamePathParentTuple(metadata.Id),
                Hash = hash,
                Size = size,
                StoreMd5 = md5,
                GameId = metadata.Id,
            };
        }

        await tx.Commit();

        _logger.LogInformation("GOG lists {StoreFiles} files for {Game} (build {Build}, {Version}): {Matching} match the game folder, {Different} differ, read {Read} files",
            storeFiles.Count, installation.Game.DisplayName, buildId, list.VersionName, matching.Count, different, toRead.Count);
        return new StoreGameFileVerification(storeFiles.Count, matching.Count, different);
    }

    /// <summary>
    /// MD5s of game files, read by the Rust library on the real disk.
    /// </summary>
    private async Task<Md5Value?[]> HashFiles(GameInstallation installation, GamePath[] paths, CancellationToken cancellationToken)
    {
        var fullPaths = paths.Select(path => installation.Locations.ToAbsolutePath(path)).ToArray();
        if (fullPaths.Length > 0 && RealDisk.Is(fullPaths[0].FileSystem))
        {
            var hex = await Task.Run(() => NativeFileIndexer.Md5Files(fullPaths.Select(p => p.ToNativeSeparators(p.FileSystem.OS)).ToArray(), cancellationToken: cancellationToken), cancellationToken);
            return hex.Select(h => h is null ? (Md5Value?)null : Md5Value.FromHex(h)).ToArray();
        }

        // In-memory file systems (tests, Wine prefix overlays)
        var result = new Md5Value?[fullPaths.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, fullPaths.Length), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (i, token) =>
        {
            try
            {
                await using var stream = fullPaths[i].Read();
                result[i] = await Md5Hasher.HashAsync(stream, cancellationToken: token);
            }
            catch (IOException)
            {
                result[i] = null;
            }
        });
        return result;
    }
}
