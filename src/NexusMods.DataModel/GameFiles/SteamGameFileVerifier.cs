using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Abstractions.Steam;
using NexusMods.Abstractions.Steam.DTOs;
using NexusMods.Abstractions.Steam.Values;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Native.FileSystems;
using NexusMods.Native.Steam;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Hashes;

namespace NexusMods.DataModel.GameFiles;

/// <summary>
/// Checks a Steam game folder against the depot manifests of the installed version, as Steam lists them.
/// </summary>
/// <remarks>
/// Steam lists the path, size and SHA-1 of every file. Getting the manifests needs a Steam account that owns
/// the game. A file counts as an original game file when its size and SHA-1 match. SHA-1s that were confirmed
/// before are stored, so a later check only reads files whose content changed. Which depot and branch each installed
/// manifest belongs to (and the DLC app id of a DLC depot) is read from Steam's app manifest (<c>appmanifest_&lt;appid&gt;.acf</c>) by the Rust library;
/// depots are never guessed.
/// </remarks>
internal class SteamGameFileVerifier : IStoreGameFileVerifier
{
    private readonly ILogger _logger;
    private readonly IConnection _connection;
    private readonly IFileHashesService _fileHashesService;
    private readonly ISteamSession? _steamSession;
    private readonly ISteamAccount? _account;
    private readonly IServiceProvider _serviceProvider;

    public SteamGameFileVerifier(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<SteamGameFileVerifier>>();
        _connection = serviceProvider.GetRequiredService<IConnection>();
        _fileHashesService = serviceProvider.GetRequiredService<IFileHashesService>();
        _steamSession = serviceProvider.GetService<ISteamSession>();
        _account = serviceProvider.GetService<ISteamAccount>();
    }

    public bool Supports(GameInstallation installation)
    {
        return _steamSession is not null &&
               installation.LocatorResult.Store == GameStore.Steam &&
               uint.TryParse(installation.LocatorResult.StoreIdentifier, out _);
    }

    public ValueTask<bool> IsSignedIn()
    {
        // One Steam sign-in is shared by every Steam game
        return ValueTask.FromResult(_steamSession is not null && _account is not null && _account.Current.IsUsable);
    }

    public async Task<StoreGameFileVerification> VerifyAndRecord(GameInstallation installation, LocatorId[]? locatorIds = null, CancellationToken cancellationToken = default)
    {
        locatorIds = (locatorIds ?? installation.LocatorResult.LocatorIds.ToArray()).Distinct().ToArray();
        if (!Supports(installation)) throw new NotSupportedException($"Can't ask the store of {installation.Game.DisplayName} for its files");

        var session = _steamSession!;
        var appId = AppId.From(uint.Parse(installation.LocatorResult.StoreIdentifier));
        var manifestIds = locatorIds
            .Select(id => ulong.TryParse(id.Value, out var parsed) ? ManifestId.From(parsed) : (ManifestId?)null)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .ToArray();

        await session.Connect(cancellationToken);

        var manifests = await GetManifests(session, installation, appId, manifestIds, cancellationToken);

        // Directories are listed too, with an all-zero hash
        var storeFiles = new Dictionary<GamePath, Manifest.FileData>();
        foreach (var manifest in manifests)
        {
            foreach (var file in manifest.Files)
            {
                if (file.Hash == default(Sha1Value)) continue;
                storeFiles[new GamePath(LocationId.Game, file.Path)] = file;
            }
        }

        // Make sure the disk state is current, as Steam may just have patched the game. This can run before the
        // first loadout exists, so manage the installation first.
        await _serviceProvider.GetRequiredService<ILoadoutManager>().ManageInstallation(installation);
        var synchronizer = installation.GetGame().Synchronizer;
        var metadata = await synchronizer.ReindexState(installation);

        var diskState = DiskStateEntry.FindByGame(metadata.Db, metadata)
            .ToDictionary(entry => (GamePath)entry.Path);
        var previous = LocalGameFile.FindByGame(metadata.Db, metadata)
            .ToDictionary(file => (GamePath)file.Path);

        var matching = new ConcurrentDictionary<GamePath, (Hash Hash, Size Size, Sha1Value Sha1)>();
        var different = 0;
        var toRead = new List<(GamePath Path, DiskStateEntry.ReadOnly Disk, Sha1Value Sha1)>();

        foreach (var (path, storeFile) in storeFiles)
        {
            // Confirmed before with the same content: no need to read it again. This also keeps a game file that a
            // mod replaced on disk, so it can be put back when the mod is removed.
            if (previous.TryGetValue(path, out var known) &&
                LocalGameFile.StoreSha1.TryGetValue(known, out var knownSha1) &&
                knownSha1 == storeFile.Hash)
            {
                matching[path] = (known.Hash, known.Size, knownSha1);
                if (diskState.TryGetValue(path, out var unchanged) && unchanged.Hash != known.Hash) different++;
                continue;
            }

            if (!diskState.TryGetValue(path, out var disk)) continue;
            if (disk.Size != storeFile.Size)
            {
                different++;
                continue;
            }

            toRead.Add((path, disk, storeFile.Hash));
        }

        // Steam can spell a path with other casing than the disk
        var fullPaths = DiskCasing.Resolve(toRead.Select(item => (installation.Locations[item.Path.LocationId].Path, item.Path.Path)).ToArray())
            .Zip(toRead, (fullPath, item) => (item.Path, fullPath))
            .ToDictionary();

        await Parallel.ForEachAsync(toRead, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (item, token) =>
        {
            await using var stream = fullPaths[item.Path].Read();
            var sha1 = await Sha1Hasher.HashAsync(stream, cancellationToken: token);
            if (sha1 == item.Sha1)
                matching[item.Path] = (item.Disk.Hash, item.Disk.Size, sha1);
            else
                Interlocked.Increment(ref different);
        });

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

        foreach (var (path, (hash, size, sha1)) in matching)
        {
            if (knownToDatabase.Contains(path)) continue;
            _ = new LocalGameFile.New(tx)
            {
                Path = path.ToGamePathParentTuple(metadata.Id),
                Hash = hash,
                Size = size,
                StoreSha1 = sha1,
                GameId = metadata.Id,
            };
        }

        await tx.Commit();

        _logger.LogInformation("Steam lists {StoreFiles} files for {Game}: {Matching} match the game folder, {Different} differ, read {Read} files",
            storeFiles.Count, installation.Game.DisplayName, matching.Count, different, toRead.Count);
        return new StoreGameFileVerification(storeFiles.Count, matching.Count, different);
    }

    /// <summary>
    /// Downloads the depot manifests of <paramref name="manifestIds"/>. Steam's app manifest in the game's library
    /// says which depot each one belongs to and which branch the files come from, so every manifest is asked for
    /// exactly once, from its own depot.
    /// </summary>
    private async Task<List<Manifest>> GetManifests(ISteamSession session, GameInstallation installation, AppId appId, ManifestId[] manifestIds, CancellationToken cancellationToken)
    {
        var installed = NativeSteam.InstalledApp(RealDisk.PathOf(installation.LocatorResult.Path), appId.Value, cancellationToken);
        var result = new List<Manifest>();

        foreach (var manifestId in manifestIds)
        {
            var depot = installed.InstalledDepots.FirstOrDefault(depot => depot.ManifestId == manifestId.Value);
            if (depot is null)
            {
                throw new InvalidOperationException(
                    $"Steam's app manifest of {installation.Game.DisplayName} doesn't list depot manifest {manifestId.Value}. " +
                    $"Steam may be updating the game; try again once Steam has finished.");
            }

            // A DLC's depot is Steam's under the DLC's own app id, not the game's
            var depotAppId = depot.DlcAppId is { } dlcAppId ? AppId.From(dlcAppId) : appId;

            _logger.LogInformation("Getting the file list of depot {DepotId} manifest {ManifestId} of app {AppId} (branch {Branch}) from Steam", depot.DepotId, manifestId.Value, depotAppId.Value, installed.Branch);
            result.Add(await session.GetManifestContents(depotAppId, DepotId.From(depot.DepotId), manifestId, installed.Branch, cancellationToken));
        }

        return result;
    }
}
