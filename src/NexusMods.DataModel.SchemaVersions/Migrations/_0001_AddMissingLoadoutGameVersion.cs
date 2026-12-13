using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.DataModel.SchemaVersions.Migrations;

/// <summary>
/// Gives every loadout without a <see cref="Loadout.GameVersion"/> the default version (<c>0.0.0</c>, shown as
/// unknown). Setups imported before #85 on a machine whose store version wasn't in the file hashes database were
/// written without one, and launching the game then crashed. Since #85 the importer and the synchronizer always
/// write it, so after this migration every loadout has a version.
/// </summary>
public class _0001_AddMissingLoadoutGameVersion : ITransactionalMigration
{
    public static (MigrationId Id, string Name) IdAndName { get; } = MigrationId.ParseNameAndId(nameof(_0001_AddMissingLoadoutGameVersion));

    private EntityId[] _loadoutsWithoutVersion = [];

    /// <inheritdoc />
    public Task Prepare(IDb db)
    {
        _loadoutsWithoutVersion = Loadout.All(db)
            .Where(loadout => !loadout.Contains(Loadout.GameVersion))
            .Select(loadout => loadout.Id)
            .ToArray();

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Migrate(ITransaction tx, IDb db)
    {
        foreach (var loadout in _loadoutsWithoutVersion)
            tx.Add(loadout, Loadout.GameVersion, VanityVersion.DefaultValue);
    }
}
