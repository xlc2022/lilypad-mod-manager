using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Extensions;
using NexusMods.DataModel.SchemaVersions;
using NexusMods.DataModel.SchemaVersions.Migrations;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using Xunit;
using Xunit.Abstractions;

namespace NexusMods.Games.MountAndBlade2Bannerlord.Tests;

/// <summary>
/// The game's folder in Documents holds the player's save games and settings. The app must never touch them.
/// </summary>
public class SavesAndSettingsTests(ITestOutputHelper helper) : ABannerlordTest<SavesAndSettingsTests>(helper)
{
    [Fact]
    public void TheAppOnlyManagesTheGameFolder()
    {
        // Everything in a location is deleted together with the loadout or the game
        GameInstallation.Locations.Keys.Should().Equal(LocationId.Game);
    }

    [Fact]
    public async Task TheMigrationForgetsThemAndLeavesTheOthers()
    {
        var loadout = await Synchronizer.Synchronize(await CreateLoadout());
        var save = new GamePath(LocationId.Saves, "campaign.sav");
        var takenOffTheDisk = new GamePath(LocationId.Saves, "other.sav");
        var config = new GamePath(LocationId.Preferences, "BannerlordConfig.txt");
        var mod = new GamePath(LocationId.Game, "Modules/Mod/file.txt");

        // What older versions of the app stored
        using (var tx = Connection.BeginTransaction())
        {
            var group = AddEmptyGroup(tx, loadout, "External Changes");
            foreach (var path in new[] { save, config, takenOffTheDisk, mod })
            {
                AddFile(tx, loadout, group, path, content: null, out var hash, out _);
                if (path == mod || path == takenOffTheDisk) continue;
                _ = new DiskStateEntry.New(tx)
                {
                    Path = path.ToGamePathParentTuple(loadout.InstallationId),
                    Hash = hash,
                    Size = Size.From(1),
                    LastModified = DateTimeOffset.UtcNow,
                    GameId = loadout.InstallationId,
                };
            }

            await tx.Commit();
        }

        // Managing the game already backed up its own files
        var backedUpBefore = GameBackedUpFile.All(Connection.Db).Select(file => file.Hash).ToArray();
        var migration = ServiceProvider.GetRequiredService<_0003_DropSavesAndSettings>();
        await migration.Prepare(Connection.Db);
        using (var tx = Connection.BeginTransaction())
        {
            migration.Migrate(tx, Connection.Db);
            await tx.Commit();
        }

        Refresh(ref loadout);
        LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemWithTargetPath()
            .Select(item => (GamePath)item.TargetPath)
            .Should().Contain(mod).And.NotContain([save, config, takenOffTheDisk]);
        DiskStateEntry.FindByGame(loadout.Db, loadout.InstallationId)
            .Select(entry => (GamePath)entry.Path)
            .Should().NotContain([save, config]);

        // What is on disk is safe there; the rest is only in the file store and stays there
        GameBackedUpFile.All(loadout.Db).Select(file => file.Hash).Except(backedUpBefore)
            .Should().Equal(System.Text.Encoding.UTF8.GetBytes(takenOffTheDisk.Path).xxHash3());

        // Nothing left in the loadout is in a location the game doesn't have
        await Synchronizer.BuildSyncTree(loadout);
        await LoadoutManager.UnManage(GameInstallation);
    }

    [Fact]
    public void TheMigrationIsRegistered()
    {
        ServiceProvider.GetServices<MigrationDefinition>()
            .Should().Contain(m => m.Type == typeof(_0003_DropSavesAndSettings) && m.Id.Value == 3);
    }
}
