using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Backend.Games.Locators;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Backend.Games;

[UsedImplicitly(ImplicitUseKindFlags.InstantiatedNoFixedConstructorSignature)]
internal class GameFolderService : IGameFolderService
{
    private readonly ILogger _logger;
    private readonly IConnection _connection;
    private readonly IFileSystem _fileSystem;
    private readonly IGameRegistry _gameRegistry;
    private readonly GameFolderLocator _locator;
    private readonly SemaphoreSlim _semaphore = new(initialCount: 1, maxCount: 1);

    public GameFolderService(IServiceProvider serviceProvider)
    {
        _logger = serviceProvider.GetRequiredService<ILogger<GameFolderService>>();
        _connection = serviceProvider.GetRequiredService<IConnection>();
        _fileSystem = serviceProvider.GetRequiredService<IFileSystem>();
        _gameRegistry = serviceProvider.GetRequiredService<IGameRegistry>();
        _locator = serviceProvider.GetRequiredService<GameFolderLocator>();
    }

    public GameFolderCheck Check(AbsolutePath folder)
    {
        var (exists, found) = _locator.Inspector.Inspect(folder, _locator.RegisteredGames, searchNearby: true);
        var installations = _gameRegistry.LocateGameInstallations();

        var candidates = found
            .Select(item => ToCandidate(item, installations))
            .ToArray();

        return new GameFolderCheck(folder, exists, candidates);
    }

    public async Task<GameInstallation> Add(GameFolderCandidate candidate, CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            var game = candidate.Game;

            // Check again: the folder may have changed since it was picked, and the candidate may be hand-made.
            var (_, found) = _locator.Inspector.Inspect(candidate.Path, [game], searchNearby: false);
            if (found.Count == 0)
                throw new GameFolderException($"{candidate.Path} doesn't hold {game.DisplayName}: the game's main file isn't there.");

            var current = ToCandidate(found[0], _gameRegistry.LocateGameInstallations());
            if (current.Existing is not null)
                throw new GameFolderException($"{game.DisplayName} in {current.Path} is already in your games.");
            if (current.Conflict is not null)
                throw new GameFolderException(DescribeConflict(current));

            var pathText = current.Path.ToString();
            var hasRecord = GameFolder.FindByPath(_connection.Db, pathText).Any(folder => folder.Game == game.GameId);
            if (!hasRecord)
            {
                using var tx = _connection.BeginTransaction();
                _ = new GameFolder.New(tx)
                {
                    Game = game.GameId,
                    Path = pathText,
                };
                await tx.Commit();
            }

            _gameRegistry.ClearCache();
            var installation = FindInstallation(game, current.Path);
            if (installation is null)
            {
                // Another locator reports this game from the same store after all; don't keep a folder that can't show up.
                await DeleteRecords(game.GameId, current.Path);
                _gameRegistry.ClearCache();
                throw new GameFolderException($"{game.DisplayName} in {current.Path} can't be added next to the copy the app already found.");
            }

            _logger.LogInformation("Added the folder `{Path}` as {Game} ({Store})", current.Path, game.DisplayName, installation.LocatorResult.Store);
            return installation;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public bool IsAddedFolder(GameInstallation installation) => ReferenceEquals(installation.LocatorResult.Locator, _locator);

    public IReadOnlyList<AddedGameFolder> GetAddedFolders()
    {
        var installations = _gameRegistry.LocateGameInstallations();
        var result = new List<AddedGameFolder>();

        foreach (var entity in GameFolder.All(_connection.Db))
        {
            var path = _fileSystem.FromUnsanitizedFullPath(entity.Path);
            IGameData? game = _locator.TryGetGame(entity.Game, out var registered) ? registered : null;
            var installation = game is null
                ? null
                : installations.FirstOrDefault(x => IsAddedFolder(x) && x.Game.GameId == game.GameId && x.LocatorResult.Path == path);

            result.Add(new AddedGameFolder(game, path, installation));
        }

        return result;
    }

    public async Task<bool> Forget(AbsolutePath folder, CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            var added = GetAddedFolders().Where(x => x.Path == folder).ToArray();
            if (added.Length == 0) return false;

            foreach (var item in added)
            {
                if (item.Installation is null || !IsManaged(item.Installation)) continue;
                throw new GameFolderException($"{item.Installation.Game.DisplayName} in {folder} is still managed by the app. Remove the game from the app first, then forget the folder.");
            }

            var db = _connection.Db;
            using var tx = _connection.BeginTransaction();
            foreach (var entity in GameFolder.All(db))
            {
                if (_fileSystem.FromUnsanitizedFullPath(entity.Path) == folder) tx.Delete(entity.Id, recursive: false);
            }

            await tx.Commit();
            _gameRegistry.ClearCache();

            _logger.LogInformation("Forgot the added folder `{Path}`", folder);
            return true;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private bool IsManaged(GameInstallation installation)
    {
        if (!_gameRegistry.TryGetMetadata(installation, out var metadata)) return false;
        return Loadout.All(metadata.Db).Any(loadout => loadout.InstallationId.Value == metadata.Id && loadout.IsVisible());
    }

    private GameInstallation? FindInstallation(IGameData game, AbsolutePath path)
    {
        return _gameRegistry
            .LocateGameInstallations()
            .FirstOrDefault(x => IsAddedFolder(x) && x.Game.GameId == game.GameId && x.LocatorResult.Path == path);
    }

    private async Task DeleteRecords(GameId gameId, AbsolutePath path)
    {
        var db = _connection.Db;
        using var tx = _connection.BeginTransaction();
        foreach (var entity in GameFolder.All(db))
        {
            if (entity.Game == gameId && _fileSystem.FromUnsanitizedFullPath(entity.Path) == path) tx.Delete(entity.Id, recursive: false);
        }

        await tx.Commit();
    }

    private static GameFolderCandidate ToCandidate(GameFolderInspector.Found found, IReadOnlyList<GameInstallation> installations)
    {
        var sameGame = installations.Where(x => x.Game.GameId == found.Game.GameId).ToArray();
        var existing = sameGame.FirstOrDefault(x => x.LocatorResult.Path == found.Root);
        var conflict = existing is null ? sameGame.FirstOrDefault(x => x.LocatorResult.Store == found.Store) : null;

        return new GameFolderCandidate(found.Game, found.Root, found.Exact, found.Store, existing, conflict);
    }

    private static string DescribeConflict(GameFolderCandidate candidate)
    {
        var conflict = candidate.Conflict!;
        var copy = candidate.Store == GameStore.ManuallyAdded ? "an added copy" : $"a {candidate.Store} copy";
        return $"The app already has {copy} of {candidate.Game.DisplayName} in {conflict.LocatorResult.Path}, and it can keep only one copy of a game per store. Remove that one first if you want to use {candidate.Path}.";
    }
}
