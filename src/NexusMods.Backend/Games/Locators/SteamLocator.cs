using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using GameFinder.StoreHandlers.Steam.Services;
using Microsoft.Extensions.Logging;
using NexusMods.Native;
using NexusMods.Native.Steam;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Native.FileSystems;

namespace NexusMods.Backend.Games.Locators;

/// <summary>
/// Finds games installed with Steam. The Rust library (<c>native/lilypad_core/src/steam.rs</c>) reads Steam's files;
/// there is no .NET fallback, so a failure of the library is reported instead of being hidden.
/// </summary>
internal class SteamLocator : IGameLocator
{
    private readonly ILogger _logger;
    private readonly IFileSystem _fileSystem;
    private readonly GameFinder.RegistryUtils.IRegistry? _registry;
    private readonly FrozenDictionary<uint, IGameData> _registeredGames;

    private static readonly GameStore Store = GameStore.Steam;

    public SteamLocator(IEnumerable<IGameData> games, ILoggerFactory loggerFactory, IFileSystem fileSystem, GameFinder.RegistryUtils.IRegistry? registry)
    {
        _logger = loggerFactory.CreateLogger<SteamLocator>();
        _fileSystem = fileSystem;
        _registry = registry;

        _registeredGames = games
            .SelectMany(game => game.StoreIdentifiers.SteamAppIds, (game, storeIdentifier) => new KeyValuePair<uint, IGameData>(storeIdentifier, game))
            .ToFrozenDictionary();
    }

    public IEnumerable<GameLocatorResult> Locate() => LocateNative();

    /// <summary>
    /// Candidate Steam folders in GameFinder's order: the default install paths, then the registry (Windows).
    /// </summary>
    internal IEnumerable<AbsolutePath> SteamRoots()
    {
        foreach (var path in SteamLocationFinder.GetDefaultSteamInstallationPaths(_fileSystem))
            yield return path;

        if (_registry is not null && SteamLocationFinder.TryGetSteamPathFromRegistry(_fileSystem, _registry, _logger, out var fromRegistry))
            yield return fromRegistry;
    }

    /// <summary>
    /// Finds games with the Rust library.
    /// </summary>
    /// <exception cref="NativeCallException">The library couldn't read Steam's files.</exception>
    internal IReadOnlyList<GameLocatorResult> LocateNative()
    {
        var roots = SteamRoots().Select(RealDisk.PathOf).Distinct().ToArray();
        var found = NativeSteam.Find(roots, _registeredGames.Keys);

        foreach (var error in found.Errors)
            _logger.LogWarning("Error locating games: {ErrorMessage}", error);

        if (found.SteamPath is null)
        {
            _logger.LogDebug("Steam wasn't found");
            return [];
        }

        var steamPath = _fileSystem.FromUnsanitizedFullPath(found.SteamPath);
        var results = new List<GameLocatorResult>();
        foreach (var steamGame in found.Games)
        {
            _logger.LogDebug("Found game '{GameName}' with store identifier '{StoreIdentifier}'", steamGame.Name, steamGame.AppId);
            if (!_registeredGames.TryGetValue(steamGame.AppId, out var game)) continue;

            var path = _fileSystem.FromUnsanitizedFullPath(steamGame.Path);
            var linuxCompatibilityDataProvider = steamGame.ProtonPrefix is null || GameFolderInspector.IsNativeLinuxBuild(game, path, _logger)
                ? null
                : new NativeLinuxCompatibilityDataProvider(_logger, found.SteamPath, steamGame.LastOwner, steamGame.AppId, _fileSystem.FromUnsanitizedFullPath(steamGame.ProtonPrefix));

            results.Add(new GameLocatorResult
            {
                Game = game,
                Path = path,
                LocatorIds = steamGame.InstalledDepots.Select(x => LocatorId.From(x.ManifestId.ToString())).ToImmutableArray(),
                Platform = linuxCompatibilityDataProvider is null ? OSInformation.Shared.Platform : OSPlatform.Windows,
                StoreIdentifier = steamGame.AppId.ToString(),
                Store = Store,
                Locator = this,
                LinuxCompatabilityDataProvider = linuxCompatibilityDataProvider,
            });
        }

        _logger.LogDebug("Found Steam at {SteamPath} with {Libraries} libraries", steamPath, found.Libraries.Count);
        return results;
    }

    internal class NativeLinuxCompatibilityDataProvider : ILinuxCompatabilityDataProvider
    {
        private readonly ILogger _logger;
        private readonly string _steamPath;
        private readonly ulong _owner;
        private readonly uint _appId;

        public AbsolutePath WinePrefixDirectoryPath { get; }

        public NativeLinuxCompatibilityDataProvider(ILogger logger, string steamPath, ulong owner, uint appId, AbsolutePath winePrefixDirectoryPath)
        {
            _logger = logger;
            _steamPath = steamPath;
            _owner = owner;
            _appId = appId;
            WinePrefixDirectoryPath = winePrefixDirectoryPath;
        }

        public ValueTask<ImmutableHashSet<string>> GetInstalledWinetricksComponents(CancellationToken cancellationToken)
        {
            var filePath = WineParser.GetWinetricksLogFilePath(WinePrefixDirectoryPath);
            var result = WineParser.ParseWinetricksLogFile(filePath);
            return new ValueTask<ImmutableHashSet<string>>(result);
        }

        public ValueTask<ImmutableArray<WineDllOverride>?> GetWineDllOverrides(CancellationToken cancellationToken)
        {
            string? launchOptions;
            try
            {
                launchOptions = NativeSteam.LaunchOptions(_steamPath, _owner, _appId, cancellationToken);
            }
            catch (NativeCallException e)
            {
                _logger.LogWarning(e, "Couldn't read the Steam launch options of app {AppId}", _appId);
                return new ValueTask<ImmutableArray<WineDllOverride>?>((ImmutableArray<WineDllOverride>?)null);
            }

            if (launchOptions is null) return new ValueTask<ImmutableArray<WineDllOverride>?>(ImmutableArray<WineDllOverride>.Empty);

            var section = WineParser.GetWineDllOverridesSection(launchOptions);
            var result = WineParser.ParseEnvironmentVariable(section);
            return new ValueTask<ImmutableArray<WineDllOverride>?>(result);
        }
    }
}
