using NexusMods.Abstractions.Loadouts;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.UI.Tests.Framework;

/// <summary>
/// Writes the records of loadouts, without a game folder behind them.
/// </summary>
public static class TestLoadouts
{
    /// <summary>
    /// A store that no Cyberpunk 2077 of the tests comes from, so a loadout with it belongs to a missing game.
    /// </summary>
    public static readonly GameStore MissingStore = GameStore.EGS;

    public static async Task<Loadout.ReadOnly> Create(IConnection connection, IGameData game, GameStore store, string name = "Loadout A")
    {
        using var tx = connection.BeginTransaction();
#pragma warning disable CS0618 // Type or member is obsolete
        var metadata = new GameInstallMetadata.New(tx)
        {
            Path = $"/games/{Guid.NewGuid()}",
            Name = game.DisplayName,
            Store = store,
            GameId = game.NexusModsGameId.Value,
        };
#pragma warning restore CS0618 // Type or member is obsolete

        var loadout = new Loadout.New(tx)
        {
            Name = name,
            ShortName = "A",
            InstallationId = metadata,
            LoadoutKind = LoadoutKind.Default,
            Revision = 0,
            GameVersion = VanityVersion.From("Unknown"),
        };

        var result = await tx.Commit();
        return result.Remap(loadout);
    }

    public static async Task<LoadoutItemGroup.ReadOnly> CreateGroup(IConnection connection, LoadoutId loadoutId, string name = "Mod")
    {
        using var tx = connection.BeginTransaction();
        var group = new LoadoutItemGroup.New(tx, out var id)
        {
            IsGroup = true,
            LoadoutItem = new LoadoutItem.New(tx, id)
            {
                LoadoutId = loadoutId,
                Name = name,
            },
        };

        var result = await tx.Commit();
        return result.Remap(group);
    }

    public static async Task<LoadoutFile.ReadOnly> CreateFile(IConnection connection, LoadoutItemGroup.ReadOnly group, GamePath path, Hash hash = default, Size size = default)
    {
        var loadoutId = group.AsLoadoutItem().LoadoutId;

        using var tx = connection.BeginTransaction();
        var file = new LoadoutFile.New(tx, out var id)
        {
            LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, id)
            {
                LoadoutItem = new LoadoutItem.New(tx, id)
                {
                    LoadoutId = loadoutId,
                    ParentId = group,
                    Name = path.Path,
                },
                TargetPath = path.ToGamePathParentTuple(loadoutId),
            },
            Hash = hash,
            Size = size,
        };

        var result = await tx.Commit();
        return result.Remap(file);
    }
}
