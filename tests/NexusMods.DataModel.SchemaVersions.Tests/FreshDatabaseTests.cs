using FluentAssertions;
using NexusMods.MnemonicDB.Abstractions;

namespace NexusMods.DataModel.SchemaVersions.Tests;

/// <summary>
/// Starting the app on a new database: set up the schema at the newest migration, then run the migrations on the
/// next start.
/// </summary>
public class FreshDatabaseTests(IConnection connection, MigrationService migrations, IEnumerable<MigrationDefinition> definitions)
{
    [Fact]
    public async Task ANewDatabaseIsSetUpAndNeedsNoMigrations()
    {
        await migrations.InitialSetup();
        await migrations.MigrateAll();

        var known = definitions.Select(d => d.Id.Value).Order().ToArray();
        known.Should().NotBeEmpty();

        var plan = connection.PlanMigrations(known);
        plan.Current.Should().Be(known[^1]);
        plan.Pending.Should().BeEmpty();
        plan.Newer.Should().BeFalse();
    }
}
