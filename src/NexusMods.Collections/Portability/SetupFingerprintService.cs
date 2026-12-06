using System.IO.Compression;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Native;
using NexusMods.Native.Fingerprint;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Collections.Portability;

/// <summary>
/// Result of comparing this machine's game folder with the one a setup file was exported from.
/// </summary>
[PublicAPI]
public record SetupComparisonResult(FingerprintComparison Comparison, FingerprintManifest Expected, FingerprintManifest Actual);

/// <summary>
/// Same-setup fingerprint of a game folder: which files it holds, so two machines can tell whether they run the same
/// files. Differences only ever produce warnings; nothing here blocks a launch or an import.
/// </summary>
/// <remarks>
/// The scan itself runs in the Rust library (<see cref="SetupFingerprint"/>). Hashes the app already knows from its
/// last scan of the game folder are passed in, so only files that changed since then are read again.
/// </remarks>
[PublicAPI]
public class SetupFingerprintService
{
    /// <summary>
    /// Name of the root that holds the game folder in manifests.
    /// </summary>
    public static readonly string GameRootName = LocationId.Game.ToString();

    /// <summary>
    /// Left out for every game.
    /// </summary>
    private static readonly string[] CommonExcludes = ["Game/**/*.log"];

    private readonly ILogger _logger;

    /// <summary>
    /// Constructor.
    /// </summary>
    public SetupFingerprintService(IServiceProvider serviceProvider)
    {
        _logger = serviceProvider.GetRequiredService<ILogger<SetupFingerprintService>>();
    }

    /// <summary>
    /// True when <paramref name="loadout"/> is the loadout last applied to its game folder, so the folder shows its files.
    /// </summary>
    public static bool IsApplied(Loadout.ReadOnly loadout)
    {
        var installation = loadout.Installation;
        return installation.Contains(GameInstallMetadata.LastSyncedLoadout) && installation.LastSyncedLoadout.Id == loadout.Id;
    }

    /// <summary>
    /// Scans the game folder of <paramref name="loadout"/>'s installation.
    /// </summary>
    public Task<FingerprintManifest> ScanGameFolder(Loadout.ReadOnly loadout, Action<NativeProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var installation = loadout.InstallationInstance;
        var gameFolder = installation.Locations[LocationId.Game].Path;

        var excludes = CommonExcludes.ToList();
        if (installation.Game is IHaveSetupFingerprintExcludes gameExcludes)
            excludes.AddRange(gameExcludes.SetupFingerprintExcludes);

        var cache = new List<FingerprintCacheEntry>();
        foreach (var entry in DiskStateEntry.FindByGame(loadout.Db, loadout.Installation))
        {
            GamePath path = DiskStateEntry.Path.Get(entry);
            if (path.LocationId != LocationId.Game) continue;
            cache.Add(new FingerprintCacheEntry(GameRootName, path.Path.ToString(), entry.Size.Value, entry.LastModified, entry.Hash.Value));
        }

        var request = new FingerprintScanRequest
        {
            Roots = [new FingerprintRoot(GameRootName, gameFolder.ToNativeSeparators(gameFolder.FileSystem.OS))],
            Exclude = excludes,
            Cache = cache,
        };

        return Task.Run(() =>
        {
            var manifest = SetupFingerprint.Scan(request, progress, cancellationToken);
            _logger.LogInformation("Setup fingerprint of {Folder}: {Fingerprint} ({Count} files, {Skipped} unreadable)",
                gameFolder, manifest.Fingerprint, manifest.FileCount, manifest.Skipped.Count);
            return manifest;
        }, cancellationToken);
    }

    /// <summary>
    /// Reads the fingerprint stored in a setup file, or <c>null</c> if the file has none
    /// (it was made by an older version, or the loadout wasn't applied when it was exported).
    /// </summary>
    public static async Task<FingerprintManifest?> ReadFromPackage(AbsolutePath package, CancellationToken cancellationToken = default)
    {
        await using var stream = package.Read();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var entry = zip.GetEntry(LoadoutPackage.FingerprintEntryName);
        if (entry is null) return null;

        await using var entryStream = entry.Open();
        using var buffer = new MemoryStream();
        await entryStream.CopyToAsync(buffer, cancellationToken);
        return SetupFingerprint.ReadManifest(buffer.ToArray());
    }

    /// <summary>
    /// Compares this machine's game folder with the fingerprint stored in <paramref name="package"/>.
    /// Returns <c>null</c> when the setup file has no fingerprint.
    /// </summary>
    public async Task<SetupComparisonResult?> CompareWithPackage(
        Loadout.ReadOnly loadout,
        AbsolutePath package,
        Action<NativeProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var expected = await ReadFromPackage(package, cancellationToken);
        if (expected is null) return null;

        var actual = await ScanGameFolder(loadout, progress, cancellationToken);
        var comparison = SetupFingerprint.Compare(expected, actual);
        if (!comparison.Same)
        {
            _logger.LogWarning("Game folder differs from the setup in {Package}: {Missing} missing, {Extra} extra, {Changed} changed files",
                package.FileName, comparison.Missing.Count, comparison.Extra.Count, comparison.Changed.Count);
        }

        return new SetupComparisonResult(comparison, expected, actual);
    }
}
