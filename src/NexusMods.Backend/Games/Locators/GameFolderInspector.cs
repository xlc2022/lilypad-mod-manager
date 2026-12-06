using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using NexusMods.Native;
using NexusMods.Native.Games;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;

namespace NexusMods.Backend.Games.Locators;

/// <summary>
/// Works out which games a folder holds and which store installed them. The disk work is done by the Rust library
/// (<see cref="NativeGameFolder"/>); folders on a file system Rust can't see (in-memory tests) are checked with
/// .NET code that only looks for the game's main file.
/// </summary>
internal sealed class GameFolderInspector
{
    /// <summary>
    /// A game found in a folder.
    /// </summary>
    internal sealed record Found(
        IGameData Game,
        AbsolutePath Root,
        bool Exact,
        GameFolderPlatform Platform,
        GameFolderSteamInstall? Steam,
        GameFolderGogInstall? Gog)
    {
        /// <summary>
        /// The store the folder's own files name, or <see cref="GameStore.ManuallyAdded"/>.
        /// </summary>
        public GameStore Store => Steam is not null ? GameStore.Steam : Gog is not null ? GameStore.GOG : GameStore.ManuallyAdded;
    }

    /// <summary>
    /// Same number of folders above the picked one as the Rust code tries.
    /// </summary>
    private const int MaxLevelsUp = 6;

    private readonly ILogger _logger;
    private readonly IOSInformation _os;
    private readonly Func<string?> _findSteamPath;

    /// <param name="logger">Logger.</param>
    /// <param name="os">The system the app runs on.</param>
    /// <param name="findSteamPath">Returns the folder Steam is installed in, or null. Used to read launch options.</param>
    public GameFolderInspector(ILogger logger, IOSInformation os, Func<string?> findSteamPath)
    {
        _logger = logger;
        _os = os;
        _findSteamPath = findSteamPath;
    }

    /// <summary>
    /// Looks for <paramref name="games"/> in <paramref name="folder"/>. With <paramref name="searchNearby"/>, the
    /// folders above it and directly inside it are tried too.
    /// </summary>
    public (bool Exists, IReadOnlyList<Found> Found) Inspect(AbsolutePath folder, IEnumerable<IGameData> games, bool searchNearby)
    {
        var signatures = new List<(IGameData Game, RelativePath PrimaryFile)>();
        foreach (var game in games)
        {
            if (TryGetPrimaryFile(game, folder, out var primaryFile)) signatures.Add((game, primaryFile));
        }

        // Rust reads the real disk. In-memory file systems (tests) are not on it, and a Wine prefix overlay maps
        // paths that mean something else there, so those are checked with .NET.
        if (folder.FileSystem is FileSystem)
        {
            try
            {
                var result = InspectNative(folder, signatures, searchNearby);
                if (result.Exists || !folder.DirectoryExists()) return result;
            }
            catch (Exception e) when (e is NativeCallException or DllNotFoundException or EntryPointNotFoundException)
            {
                _logger.LogWarning(e, "The native check of `{Folder}` failed, checking with .NET instead", folder);
            }
        }

        return InspectManaged(folder, signatures, searchNearby);
    }

    /// <summary>
    /// Turns a found game into what a locator reports.
    /// </summary>
    /// <param name="found">The game.</param>
    /// <param name="locator">The locator reporting it.</param>
    /// <param name="fallbackIdentifier">Store identifier to use when the folder names no store.</param>
    public GameLocatorResult ToLocatorResult(Found found, IGameLocator locator, string fallbackIdentifier)
    {
        var fileSystem = found.Root.FileSystem;

        if (found.Steam is { } steam)
        {
            // Same as the Steam locator: a game that has a Proton prefix is the Windows build.
            ILinuxCompatabilityDataProvider? compatibility = null;
            if (_os.IsLinux && steam.WinePrefix is not null)
            {
                // The DLL overrides mods need are in the Steam launch options, which belong to the Steam installation
                // and not to the library folder the game is in.
                var winePrefix = fileSystem.FromUnsanitizedFullPath(steam.WinePrefix);
                var steamPath = _findSteamPath();
                compatibility = steamPath is not null
                    ? new SteamLocator.NativeLinuxCompatibilityDataProvider(_logger, steamPath, steam.LastOwner, steam.AppId, winePrefix)
                    : new WinePrefixDataProvider(winePrefix);
            }

            return new GameLocatorResult
            {
                Game = found.Game,
                Path = found.Root,
                Store = GameStore.Steam,
                StoreIdentifier = steam.AppId.ToString(),
                LocatorIds = [..steam.ManifestIds.Select(LocatorId.From)],
                Locator = locator,
                Platform = compatibility is null ? _os.Platform : OSPlatform.Windows,
                LinuxCompatabilityDataProvider = compatibility,
            };
        }

        if (found.Gog is { } gog)
        {
            // Same ids as the GOG locator: the build first, then the installed DLCs.
            var locatorIds = ImmutableArray.CreateBuilder<LocatorId>();
            if (gog.BuildId is not null) locatorIds.Add(LocatorId.From(gog.BuildId));
            locatorIds.AddRange(gog.DlcProductIds.Select(id => LocatorId.From(id.ToString())));

            return new GameLocatorResult
            {
                Game = found.Game,
                Path = found.Root,
                Store = GameStore.GOG,
                StoreIdentifier = gog.ProductId.ToString(),
                LocatorIds = locatorIds.ToImmutable(),
                Locator = locator,
            };
        }

        return new GameLocatorResult
        {
            Game = found.Game,
            Path = found.Root,
            Store = GameStore.ManuallyAdded,
            StoreIdentifier = fallbackIdentifier,
            LocatorIds = ImmutableArray<LocatorId>.Empty,
            Locator = locator,
        };
    }

    private (bool Exists, IReadOnlyList<Found> Found) InspectNative(
        AbsolutePath folder,
        List<(IGameData Game, RelativePath PrimaryFile)> signatures,
        bool searchNearby)
    {
        var byId = new Dictionary<string, IGameData>();
        var nativeSignatures = new List<GameFolderSignature>();
        foreach (var (game, primaryFile) in signatures)
        {
            var id = game.GameId.Value.ToString();
            if (!byId.TryAdd(id, game)) continue;

            nativeSignatures.Add(new GameFolderSignature(
                Id: id,
                PrimaryFile: primaryFile.ToString().Replace('\\', '/'),
                SteamAppIds: game.StoreIdentifiers.SteamAppIds,
                GogProductIds: game.StoreIdentifiers.GOGProductIds.Where(x => x >= 0).Select(x => (ulong)x).ToArray()
            ));
        }

        var inspection = NativeGameFolder.Inspect(folder.ToNativeSeparators(_os), nativeSignatures, searchNearby);

        var found = inspection.Matches
            .Select(match => new Found(
                Game: byId[match.Id],
                Root: match.Exact ? folder : folder.FileSystem.FromUnsanitizedFullPath(match.Root),
                Exact: match.Exact,
                Platform: match.Platform,
                Steam: match.Steam,
                Gog: match.Gog))
            .ToArray();

        return (inspection.Exists, found);
    }

    private static (bool Exists, IReadOnlyList<Found> Found) InspectManaged(
        AbsolutePath folder,
        List<(IGameData Game, RelativePath PrimaryFile)> signatures,
        bool searchNearby)
    {
        if (!folder.DirectoryExists()) return (false, []);

        List<AbsolutePath> candidates = [folder];
        if (searchNearby)
        {
            var current = folder;
            for (var i = 0; i < MaxLevelsUp; i++)
            {
                var parent = current.Parent;
                if (parent == current || parent.GetFullPathLength() == 0) break;
                candidates.Add(parent);
                current = parent;
            }

            candidates.AddRange(folder.EnumerateDirectories(recursive: false).Order());
        }

        var found = new List<Found>();
        foreach (var (game, primaryFile) in signatures)
        {
            foreach (var candidate in candidates)
            {
                if (!candidate.Combine(primaryFile).FileExists) continue;
                found.Add(new Found(game, candidate, Exact: candidate == folder, GameFolderPlatform.Unknown, Steam: null, Gog: null));
                break;
            }
        }

        return (true, found);
    }

    /// <summary>
    /// Gets a game's main file relative to the game's top folder. Games don't say this directly, so ask the game
    /// where its main file would be if it were installed in <paramref name="folder"/>.
    /// </summary>
    private bool TryGetPrimaryFile(IGameData game, AbsolutePath folder, out RelativePath primaryFile)
    {
        primaryFile = default(RelativePath);
        try
        {
            var probe = new GameLocatorResult
            {
                Game = game,
                Path = folder,
                Store = GameStore.ManuallyAdded,
                StoreIdentifier = string.Empty,
                LocatorIds = ImmutableArray<LocatorId>.Empty,
                Locator = ProbeLocator.Instance,
            };

            var locations = GameLocations.Create(game.GetLocations(folder.FileSystem, probe));
            var absolute = locations.ToAbsolutePath(game.GetPrimaryFile(new GameInstallation(probe, locations)));
            if (absolute == folder || !absolute.InFolder(folder)) return false;

            primaryFile = absolute.RelativeTo(folder);
            return primaryFile != default(RelativePath);
        }
        catch (Exception e)
        {
            // Expected for games whose folders can't be worked out on this system (no stack trace: it runs for every check)
            _logger.LogDebug("Can't tell where the main file of {Game} is, so it can't be found in a folder: {Reason}", game.DisplayName, e.Message);
            return false;
        }
    }

    private sealed class ProbeLocator : IGameLocator
    {
        public static readonly ProbeLocator Instance = new();
        public IEnumerable<GameLocatorResult> Locate() => [];
    }

    /// <summary>
    /// A Proton prefix found next to a Steam library folder, when the Steam installation itself wasn't found.
    /// </summary>
    private sealed class WinePrefixDataProvider(AbsolutePath winePrefixDirectoryPath) : ILinuxCompatabilityDataProvider
    {
        public AbsolutePath WinePrefixDirectoryPath { get; } = winePrefixDirectoryPath;

        // The overrides are in the Steam launch options, which can't be read without the Steam installation.
        public ValueTask<ImmutableArray<WineDllOverride>> GetWineDllOverrides(CancellationToken cancellationToken)
            => new(ImmutableArray<WineDllOverride>.Empty);

        public ValueTask<ImmutableHashSet<string>> GetInstalledWinetricksComponents(CancellationToken cancellationToken)
        {
            var filePath = WineParser.GetWinetricksLogFilePath(WinePrefixDirectoryPath);
            return new ValueTask<ImmutableHashSet<string>>(WineParser.ParseWinetricksLogFile(filePath));
        }
    }
}
