using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using DynamicData.Kernel;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Backend.Games.Locators;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Backend.Games;

[UsedImplicitly(ImplicitUseKindFlags.InstantiatedNoFixedConstructorSignature)]
internal class GameRegistry : IGameRegistry
{
    private readonly ILogger _logger;
    private readonly IConnection _connection;

    private readonly Lazy<IGameLocator[]> _locators;
    private readonly Lock _lock = new();

    private Optional<ImmutableArray<GameInstallation>> _cachedInstallations = Optional<ImmutableArray<GameInstallation>>.None;

    // What the last run found. Kept after the cache is cleared so that an installation that didn't change stays the
    // same object: running jobs and open pages hold on to installations and compare them.
    private ImmutableArray<GameInstallation> _previousInstallations = ImmutableArray<GameInstallation>.Empty;

    public GameRegistry(IServiceProvider serviceProvider)
    {
        _logger = serviceProvider.GetRequiredService<ILogger<GameRegistry>>();
        _connection = serviceProvider.GetRequiredService<IConnection>();
        // Folders the user added come last, so that a copy a store locator finds wins over the same copy added by hand.
        _locators = new Lazy<IGameLocator[]>(() => serviceProvider.GetServices<IGameLocator>().OrderBy(locator => locator is GameFolderLocator).ToArray());
    }

    public void ClearCache()
    {
        _cachedInstallations = Optional<ImmutableArray<GameInstallation>>.None;
    }

    public ImmutableArray<GameInstallation> LocateGameInstallations()
    {
        if (_cachedInstallations.HasValue) return _cachedInstallations.Value;

        lock (_lock)
        {
            if (_cachedInstallations.HasValue) return _cachedInstallations.Value;

            var results = new List<GameInstallation>();

            _logger.LogDebug("Using {Count} game locators", _locators.Value.Length);
            foreach (var locator in _locators.Value)
            {
                try
                {
                    foreach (var locatorResult in locator.Locate())
                    {
                        try
                        {
                            if (locator is GameFolderLocator && TryGetCopyHidingAddedFolder(results, locatorResult, out var hiddenBy))
                            {
                                _logger.LogInformation("Skipping the added folder '{Path}' of '{Game}': the app already has the '{Store}' copy at '{OtherPath}'", locatorResult.Path, locatorResult.Game.DisplayName, hiddenBy.LocatorResult.Store, hiddenBy.LocatorResult.Path);
                                continue;
                            }

                            if (!TryReusePrevious(locatorResult, out var installation))
                            {
                                var resolvedLocations = locatorResult.Game.GetLocations(locatorResult.Path.FileSystem, locatorResult);
                                var gameLocations = GameLocations.Create(resolvedLocations);
                                installation = new GameInstallation(locatorResult, gameLocations);
                            }

                            results.Add(installation);

                            if (_logger.IsEnabled(LogLevel.Information))
                            {
                                // string.Join, not Aggregate: a folder the user added can have no locator ids
                                var locatorIds = string.Join(", ", installation.LocatorResult.LocatorIds
                                    .Select(x => x.Value)
                                    .Order(StringComparer.OrdinalIgnoreCase));

                                _logger.LogInformation("Found game installation for '{Game}' installed using '{Store}' at '{Path}' with locator IDs {LocatorIds}", installation.Game.DisplayName, installation.LocatorResult.Store, installation.LocatorResult.Path, locatorIds);
                            }
                        }
                        catch (Exception e)
                        {
                            _logger.LogError(e, "Exception while locating a game with locator {Locator}", locator.GetType());
                        }
                    }
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Exception while locating games with locator {Locator}", locator.GetType());
                }
            }

            var installations = results.ToImmutableArray();
            _previousInstallations = installations;
            _cachedInstallations = installations;

            _logger.LogInformation("Found {Count} game installations", installations.Length);
            return installations;
        }
    }

    /// <summary>
    /// The app keeps one installation per game and store (see <see cref="TryGetMetadata"/>), so a folder the user
    /// added is left out when the same folder, or another copy from the same store, was already found.
    /// </summary>
    private static bool TryGetCopyHidingAddedFolder(List<GameInstallation> found, GameLocatorResult addedFolder, [NotNullWhen(true)] out GameInstallation? hiddenBy)
    {
        foreach (var other in found)
        {
            if (other.Game.GameId != addedFolder.Game.GameId) continue;
            if (other.LocatorResult.Path != addedFolder.Path && other.LocatorResult.Store != addedFolder.Store) continue;

            hiddenBy = other;
            return true;
        }

        hiddenBy = null;
        return false;
    }

    /// <summary>
    /// Finds the installation the previous run made for the same result, if nothing about it changed.
    /// </summary>
    private bool TryReusePrevious(GameLocatorResult locatorResult, [NotNullWhen(true)] out GameInstallation? installation)
    {
        foreach (var previous in _previousInstallations)
        {
            var other = previous.LocatorResult;
            if (!ReferenceEquals(other.Locator, locatorResult.Locator)) continue;
            if (!ReferenceEquals(other.Game, locatorResult.Game)) continue;
            if (other.Store != locatorResult.Store || other.StoreIdentifier != locatorResult.StoreIdentifier) continue;
            if (other.Path != locatorResult.Path || other.Platform != locatorResult.Platform) continue;
            if (!other.LocatorIds.SequenceEqual(locatorResult.LocatorIds)) continue;
            if (other.LinuxCompatabilityDataProvider?.WinePrefixDirectoryPath != locatorResult.LinuxCompatabilityDataProvider?.WinePrefixDirectoryPath) continue;

            installation = previous;
            return true;
        }

        installation = null;
        return false;
    }

    public bool TryGetGameInstallation(Loadout.ReadOnly loadout, [NotNullWhen(true)] out GameInstallation? gameInstallation)
    {
        var metadata = loadout.Installation;
        foreach (var installation in LocateGameInstallations())
        {
            if (installation.Game.NexusModsGameId != metadata.GameId) continue;
            if (installation.LocatorResult.Store != metadata.Store) continue;

            gameInstallation = installation;
            return true;
        }

        gameInstallation = null;
        return false;
    }

    public bool TryGetMetadata(GameInstallation installation, out GameInstallMetadata.ReadOnly result)
    {
        // TODO: use game id instead of nexus mods game id
        var gameId = installation.Game.NexusModsGameId;
        if (!gameId.HasValue)
        {
            result = default(GameInstallMetadata.ReadOnly);
            return false;
        }

        var allMetadata = GameInstallMetadata.FindByGameId(_connection.Db, gameId.Value);
        foreach (var metadata in allMetadata)
        {
            if (metadata.Store != installation.LocatorResult.Store) continue;
            result = metadata;
            return true;
        }

        result = default(GameInstallMetadata.ReadOnly);
        return false;
    }
}
