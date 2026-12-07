using FluentAssertions;
using NexusMods.MnemonicDB.Abstractions;

namespace NexusMods.DataModel.SchemaVersions.Tests;

/// <summary>
/// Starting the app on a new database: set up the schema, then run the migrations on the next start.
/// </summary>
public class FreshDatabaseTests(IConnection connection, MigrationService migrations)
{
    [Fact]
    public async Task ANewDatabaseIsSetUpAndNeedsNoMigrations()
    {
        await migrations.InitialSetup();
        await migrations.MigrateAll();

        var plan = connection.PlanMigrations([]);
        plan.Current.Should().Be(0);
        plan.Pending.Should().BeEmpty();
        plan.Newer.Should().BeFalse();
    }
}
