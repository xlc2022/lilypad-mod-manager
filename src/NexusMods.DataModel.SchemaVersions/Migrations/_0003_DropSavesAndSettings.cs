using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Extensions;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.NexusModsApi;

namespace NexusMods.DataModel.SchemaVersions.Migrations;

/// <summary>
/// Removes the save games and settings of Bannerlord, Skyrim Special Edition and Fallout 4 from all loadouts and from
/// the recorded state of the disk. These games used to list their folders in Documents as game locations, so the files
/// in them were deleted together with the loadout or the game. The games don't list them any more, and a record in a
/// location the game doesn't have can't be applied. The files on disk stay as they are. Contents that are not on disk,
/// because another loadout was applied since, are kept in the file store like backups.
/// </summary>
public class _0003_DropSavesAndSettings : ITransactionalMigration
{
    public static (MigrationId Id, string Name) IdAndName { get; } = MigrationId.ParseNameAndId(nameof(_0003_DropSavesAndSettings));

    private static readonly Dictionary<NexusModsGameId, LocationId[]> DroppedLocations = new()
    {
        // Mount & Blade II: Bannerlord
        { NexusModsGameId.From(3174), [LocationId.Saves, LocationId.Preferences] },
        // Skyrim Special Edition
        { NexusModsGameId.From(1704), [LocationId.Preferences] },
        // Fallout 4
        { NexusModsGameId.From(1151), [LocationId.Preferences] },
    };

    private readonly ILogger<_0003_DropSavesAndSettings> _logger;
    private readonly List<EntityId> _toDelete = [];
    private readonly HashSet<(GameInstallMetadataId Installation, Hash Hash)> _toKeep = [];

    public _0003_DropSavesAndSettings(ILogger<_0003_DropSavesAndSettings> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public Task Prepare(IDb db)
    {
        foreach (var installation in GameInstallMetadata.All(db))
        {
            if (!DroppedLocations.TryGetValue(installation.GameId, out var locations)) continue;

            var onDisk = new Dictionary<GamePath, Hash>();
            foreach (var entry in DiskStateEntry.FindByGame(db, installation))
            {
                if (!locations.Contains(entry.Path.Item2)) continue;
                onDisk[entry.Path] = entry.Hash;
                _toDelete.Add(entry.Id);
            }

            foreach (var loadout in Loadout.All(db).Where(loadout => loadout.InstallationId == installation.GameInstallMetadataId))
            {
                foreach (var item in LoadoutItem.FindByLoadout(db, loadout).OfTypeLoadoutItemWithTargetPath())
                {
                    if (!locations.Contains(item.TargetPath.Item2)) continue;
                    _toDelete.Add(item.Id);

                    if (!item.TryGetAsLoadoutFile(out var file)) continue;
                    GamePath path = item.TargetPath;
                    if (onDisk.TryGetValue(path, out var hashOnDisk) && hashOnDisk == file.Hash) continue;
                    if (_toKeep.Add((installation.GameInstallMetadataId, file.Hash)))
                        _logger.LogWarning("`{Path}` of loadout `{Loadout}` isn't on disk and is no longer part of the loadout. Its contents are stored as `{Hash}`", path, loadout.Name, file.Hash);
                }
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Migrate(ITransaction tx, IDb db)
    {
        foreach (var id in _toDelete)
            tx.Delete(id, recursive: false);

        foreach (var (installation, hash) in _toKeep)
        {
            _ = new GameBackedUpFile.New(tx)
            {
                GameInstallId = installation,
                Hash = hash,
            };
        }
    }
}
