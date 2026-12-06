using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using GameFinder.StoreHandlers.Steam;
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
/// GameFinder's Steam handler is the fallback for non-real file systems, native failures, or when the environment
/// variable <c>LILYPAD_MANAGED_STEAM=1</c> is set.
/// </summary>
internal class SteamLocator : IGameLocator
{
    /// <summary>
    /// Set to <c>1</c> to find Steam games with GameFinder instead of the Rust library.
    /// </summary>
    internal const string ManagedSteamEnvironmentVariable = "LILYPAD_MANAGED_STEAM";

    private readonly ILogger _logger;
    private readonly SteamHandler _handler;
    private readonly IFileSystem _fileSystem;
    private readonly GameFinder.RegistryUtils.IRegistry? _registry;
    private readonly bool _useNative;

    /// <summary>Whether Steam is read by the Rust library.</summary>
    internal bool UsesNative => _useNative;
    private readonly FrozenDictionary<uint, IGameData> _registeredGames;

    private static readonly GameStore Store = GameStore.Steam;

    public SteamLocator(IEnumerable<IGameData> games, ILoggerFactory loggerFactory, IFileSystem fileSystem, GameFinder.RegistryUtils.IRegistry? registry)
        : this(games, loggerFactory, fileSystem, registry, useNative: null) { }

    /// <param name="useNative">Force the Rust (<c>true</c>) or GameFinder (<c>false</c>) path; <c>null</c> decides as usual.</param>
    internal SteamLocator(IEnumerable<IGameData> games, ILoggerFactory loggerFactory, IFileSystem fileSystem, GameFinder.RegistryUtils.IRegistry? registry, bool? useNative)
    {
        _logger = loggerFactory.CreateLogger<SteamLocator>();
        _fileSystem = fileSystem;
        _registry = registry;
        _useNative = useNative ?? (RealDisk.Is(fileSystem) && Environment.GetEnvironmentVariable(ManagedSteamEnvironmentVariable) != "1");

        _handler = new SteamHandler(
            fileSystem: fileSystem,
            registry: registry,
            logger: loggerFactory.CreateLogger<SteamHandler>()
        );

        _registeredGames = games
            .SelectMany(game => game.StoreIdentifiers.SteamAppIds, (game, storeIdentifier) => new KeyValuePair<uint, IGameData>(storeIdentifier, game))
            .ToFrozenDictionary();
    }

    public IEnumerable<GameLocatorResult> Locate()
    {
        if (_useNative)
        {
            var results = LocateNative();
            if (results is not null) return results;
        }

        return LocateManaged();
    }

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
    /// Finds games with the Rust library. Returns <c>null</c> when the native call fails, so the caller falls back.
    /// </summary>
    internal IReadOnlyList<GameLocatorResult>? LocateNative()
    {
        SteamFindResult found;
        try
        {
            var roots = SteamRoots().Select(p => p.ToNativeSeparators(_fileSystem.OS)).Distinct().ToArray();
            found = NativeSteam.Find(roots, _registeredGames.Keys);
        }
        catch (Exception e) when (e is NativeCallException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _logger.LogWarning(e, "Couldn't find Steam games with the native library; using GameFinder");
            return null;
        }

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

            var linuxCompatibilityDataProvider = steamGame.ProtonPrefix is null
                ? null
                : new NativeLinuxCompatibilityDataProvider(_logger, found.SteamPath, steamGame.LastOwner, steamGame.AppId, _fileSystem.FromUnsanitizedFullPath(steamGame.ProtonPrefix));

            results.Add(new GameLocatorResult
            {
                Game = game,
                Path = _fileSystem.FromUnsanitizedFullPath(steamGame.Path),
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

    /// <summary>
    /// Finds games with GameFinder.
    /// </summary>
    internal IEnumerable<GameLocatorResult> LocateManaged()
    {
        foreach (var result in _handler.FindAllGames())
        {
            if (result.TryPickT1(out var errorMessage, out var gameFinderGame))
            {
                _logger.LogWarning("Error locating games: {ErrorMessage}", errorMessage.Message);
                continue;
            }

            var storeIdentifier = gameFinderGame.AppId.Value;
            _logger.LogDebug("Found game '{GameName}' with store identifier '{StoreIdentifier}'", gameFinderGame.Name, storeIdentifier);

            if (!_registeredGames.TryGetValue(storeIdentifier, out var game)) continue;

            var path = gameFinderGame.Path;

            var locatorIds = gameFinderGame.AppManifest.InstalledDepots
                .Select(x => LocatorId.From(x.Value.ManifestId.Value.ToString()))
                .ToImmutableArray();

            var winePrefixDirectoryPath = gameFinderGame.GetProtonPrefix()?.ProtonDirectory.Combine("pfx");
            var linuxCompatibilityDataProvider = winePrefixDirectoryPath is not null ? new LinuxCompatibilityDataProvider(gameFinderGame, winePrefixDirectoryPath.Value) : null;

            var platform = linuxCompatibilityDataProvider is null ? OSInformation.Shared.Platform : OSPlatform.Windows;

            yield return new GameLocatorResult
            {
                Game = game,
                Path = path,
                LocatorIds = locatorIds,
                Platform = platform,
                StoreIdentifier = storeIdentifier.ToString(),
                Store = Store,
                Locator = this,
                LinuxCompatabilityDataProvider = linuxCompatibilityDataProvider,
            };
        }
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

        public ValueTask<ImmutableArray<WineDllOverride>> GetWineDllOverrides(CancellationToken cancellationToken)
        {
            string? launchOptions;
            try
            {
                launchOptions = NativeSteam.LaunchOptions(_steamPath, _owner, _appId, cancellationToken);
            }
            catch (NativeCallException e)
            {
                _logger.LogWarning(e, "Couldn't read the Steam launch options of app {AppId}", _appId);
                launchOptions = null;
            }

            if (launchOptions is null) return new ValueTask<ImmutableArray<WineDllOverride>>(ImmutableArray<WineDllOverride>.Empty);

            var section = WineParser.GetWineDllOverridesSection(launchOptions);
            var result = WineParser.ParseEnvironmentVariable(section);
            return new ValueTask<ImmutableArray<WineDllOverride>>(result);
        }
    }

    private class LinuxCompatibilityDataProvider : ILinuxCompatabilityDataProvider
    {
        private readonly SteamGame _steamGame;

        public AbsolutePath WinePrefixDirectoryPath { get; }

        public LinuxCompatibilityDataProvider(SteamGame steamGame, AbsolutePath winePrefixDirectoryPath)
        {
            _steamGame = steamGame;
            WinePrefixDirectoryPath = winePrefixDirectoryPath;
        }

        public ValueTask<ImmutableHashSet<string>> GetInstalledWinetricksComponents(CancellationToken cancellationToken)
        {
            var filePath = WineParser.GetWinetricksLogFilePath(WinePrefixDirectoryPath);
            var result = WineParser.ParseWinetricksLogFile(filePath);
            return new ValueTask<ImmutableHashSet<string>>(result);
        }

        public ValueTask<ImmutableArray<WineDllOverride>> GetWineDllOverrides(CancellationToken cancellationToken)
        {
            var localConfigPath = SteamLocationFinder.GetUserDataDirectoryPath(_steamGame.SteamPath, _steamGame.AppManifest.LastOwner).Combine("config").Combine("localconfig.vdf");
            var parserResult = LocalUserConfigParser.ParseConfigFile(_steamGame.AppManifest.LastOwner, localConfigPath);
            if (parserResult.IsFailed || !parserResult.Value.LocalAppData.TryGetValue(_steamGame.AppId, out var localAppData))
                return new ValueTask<ImmutableArray<WineDllOverride>>(ImmutableArray<WineDllOverride>.Empty);

            var launchOptions = localAppData.LaunchOptions;
            var section = WineParser.GetWineDllOverridesSection(launchOptions);
            var result = WineParser.ParseEnvironmentVariable(section);
            return new ValueTask<ImmutableArray<WineDllOverride>>(result);
        }
    }
}
