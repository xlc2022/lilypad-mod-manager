using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.DataModel.SchemaVersions;
using NexusMods.DataModel.SchemaVersions.Migrations;
using NexusMods.Games.TestFramework;
using NexusMods.Sdk;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// Setups imported before #85 on a machine whose store version wasn't in the file hashes database were written
/// without <see cref="Loadout.GameVersion"/>, and launching the game then crashed. Migration 1 gives those loadouts
/// the default version once, at launch, and leaves every other loadout alone.
/// </summary>
public class AddMissingLoadoutGameVersionMigrationTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<AddMissingLoadoutGameVersionMigrationTests>(helper)
{
    private async Task<Loadout.ReadOnly> WithoutGameVersion(Loadout.ReadOnly loadout)
    {
        using var tx = Connection.BeginTransaction();
        tx.RetractAll(Connection.Db, loadout.Id, Loadout.GameVersion);
        var result = await tx.Commit();
        return loadout.Rebase(result.Db);
    }

    private async Task RunMigration()
    {
        var migration = ServiceProvider.GetRequiredService<_0001_AddMissingLoadoutGameVersion>();
        await migration.Prepare(Connection.Db);
        using var tx = Connection.BeginTransaction();
        migration.Migrate(tx, Connection.Db);
        await tx.Commit();
    }

    [Fact]
    public async Task ALoadoutWithoutAVersionGetsTheDefaultOne()
    {
        var loadout = await WithoutGameVersion(await CreateLoadout());
        loadout.Contains(Loadout.GameVersion).Should().BeFalse("the test removed the attribute");

        await RunMigration();

        var migrated = Loadout.Load(Connection.Db, loadout.Id);
        migrated.Contains(Loadout.GameVersion).Should().BeTrue();
        migrated.GameVersion.Should().Be(VanityVersion.DefaultValue);
    }

    [Fact]
    public async Task ALoadoutWithAVersionKeepsIt()
    {
        var loadout = await CreateLoadout();
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(loadout, Loadout.GameVersion, VanityVersion.From("2.5"));
            await tx.Commit();
        }

        await RunMigration();

        Loadout.Load(Connection.Db, loadout.Id).GameVersion.Should().Be(VanityVersion.From("2.5"));
    }

    [Fact]
    public void TheMigrationIsRegistered()
    {
        ServiceProvider.GetServices<MigrationDefinition>()
            .Should().Contain(m => m.Type == typeof(_0001_AddMissingLoadoutGameVersion) && m.Id.Value == 1);
    }
}
