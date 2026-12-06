using System.Collections.Frozen;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Native.Games;
using NexusMods.Native.Steam;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;

namespace NexusMods.Backend.Games.Locators;

/// <summary>
/// Locates the games in folders the user added (<see cref="GameFolder"/>, <see cref="IGameFolderService"/>).
/// </summary>
/// <remarks>
/// Each folder is looked at again on every run, so a folder inside a Steam library reports the depots Steam has
/// installed now, like the Steam locator does. A folder that is gone (an unplugged drive) is skipped, not forgotten.
/// </remarks>
[UsedImplicitly(ImplicitUseKindFlags.InstantiatedNoFixedConstructorSignature)]
internal class GameFolderLocator : IGameLocator
{
    private readonly ILogger _logger;
    private readonly IConnection _connection;
    private readonly IFileSystem _fileSystem;
    private readonly GameFolderInspector _inspector;
    private readonly Lazy<FrozenDictionary<GameId, IGameData>> _registeredGames;

    public GameFolderLocator(IServiceProvider serviceProvider)
    {
        _logger = serviceProvider.GetRequiredService<ILogger<GameFolderLocator>>();
        _connection = serviceProvider.GetRequiredService<IConnection>();
        _fileSystem = serviceProvider.GetRequiredService<IFileSystem>();
        _inspector = new GameFolderInspector(_logger, serviceProvider.GetService<IOSInformation>() ?? OSInformation.Shared, () => FindSteamPath(serviceProvider));

        _registeredGames = new Lazy<FrozenDictionary<GameId, IGameData>>(() => serviceProvider
            .GetServices<IGameData>()
            .DistinctBy(game => game.GameId)
            .ToFrozenDictionary(game => game.GameId));
    }

    internal GameFolderInspector Inspector => _inspector;

    /// <summary>
    /// Finds the folder Steam is installed in, the way the Steam locator does.
    /// </summary>
    private string? FindSteamPath(IServiceProvider serviceProvider)
    {
        try
        {
            var steamLocator = serviceProvider.GetServices<IGameLocator>().OfType<SteamLocator>().FirstOrDefault();
            if (steamLocator is null) return null;

            var roots = steamLocator.SteamRoots().Select(root => root.ToNativeSeparators(_fileSystem.OS)).Distinct().ToArray();
            // app id 0 is no game: only the Steam folder is wanted, not a list of every installed game
            return NativeSteam.Find(roots, appIds: [0u]).SteamPath;
        }
        catch (Exception e)
        {
            _logger.LogDebug("Couldn't find the Steam installation, so launch options of added Steam folders aren't read: {Reason}", e.Message);
            return null;
        }
    }

    internal IEnumerable<IGameData> RegisteredGames => _registeredGames.Value.Values;

    internal bool TryGetGame(GameId gameId, out IGameData game) => _registeredGames.Value.TryGetValue(gameId, out game!);

    public IEnumerable<GameLocatorResult> Locate()
    {
        foreach (var entity in GameFolder.All(_connection.Db))
        {
            if (!TryGetGame(entity.Game, out var game)) continue;

            var path = _fileSystem.FromUnsanitizedFullPath(entity.Path);
            var (exists, found) = _inspector.Inspect(path, [game], searchNearby: false);
            if (!exists)
            {
                _logger.LogWarning("The added folder `{Path}` of {Game} is not there, skipping it", path, game.DisplayName);
                continue;
            }

            // The folder was checked when it was added. If the game's main file is gone since, still report the
            // folder: the user's loadouts point at it, and they can see what is wrong from there.
            var match = found.Count > 0
                ? found[0]
                : new GameFolderInspector.Found(game, path, Exact: true, GameFolderPlatform.Unknown, Steam: null, Gog: null);

            yield return _inspector.ToLocatorResult(match, locator: this, fallbackIdentifier: entity.Id.ToString());
        }
    }
}
