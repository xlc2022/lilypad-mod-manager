using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Games;
using NexusMods.Paths;
using NexusMods.Sdk.Games;

namespace NexusMods.StandardGameLocators.TestHelpers;

public class UniversalStubbedGameLocator<TGame> : IGameLocator, IDisposable
    where TGame : IGame
{
    private readonly TemporaryPath _path;
    private readonly AbsolutePath _gameFolder;
    private readonly TGame _game;
    private readonly GameStore[] _stores;

    public LocatorId[] LocatorIds { get; set; } = [LocatorId.From("StubbedGameState.zip")];

    /// <summary>
    /// The store's id of the game (the Steam app id, for example). When not set, the first locator id is used.
    /// </summary>
    public string? StoreIdentifier { get; set; }

    /// <summary>
    /// The temporary folder that holds the game folder.
    /// </summary>
    public AbsolutePath Root => _path.Path;

    public UniversalStubbedGameLocator(
        IServiceProvider serviceProvider,
        IFileSystem fileSystem,
        TemporaryFileManager fileManager,
        Dictionary<RelativePath, byte[]>? gameFiles = null,
        GameStore[]? stores = null,
        RelativePath? gameFolder = null)
    {
        _stores = stores ?? [GameStore.Unknown];
        _path = fileManager.CreateFolder(typeof(TGame).Name);
        _game = serviceProvider.GetRequiredService<TGame>();

        // A game folder inside the temporary folder, such as `steamapps/common/<name>` to look like a store library
        _gameFolder = gameFolder is { } relative ? _path.Path.Combine(relative) : _path.Path;
        _gameFolder.CreateDirectory();

        // An installed game always has its game folder, which can be inside the folder the store reports
        foreach (var result in Locate()) _game.GetLocations(fileSystem, result)[LocationId.Game].CreateDirectory();

        if (gameFiles is null) return;
        foreach (var gameFile in gameFiles)
        {
            var gameFilePath = _gameFolder.Combine(gameFile.Key);
            using var stream = fileSystem.CreateFile(gameFilePath);
            stream.Write(gameFile.Value, 0, gameFile.Value.Length);
        }
    }

    public IEnumerable<GameLocatorResult> Locate()
    {
        foreach (var store in _stores)
        {
            yield return new GameLocatorResult
            {
                Game = _game,
                Locator = this,
                LocatorIds = [..LocatorIds],
                Store = store,
                Path = _gameFolder,
                StoreIdentifier = StoreIdentifier ?? LocatorIds[0].Value,
            };
        }
    }

    public void Dispose()
    {
        _path.Dispose();
    }
}
