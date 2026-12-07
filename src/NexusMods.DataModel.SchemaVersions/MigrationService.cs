using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.MnemonicDB.Abstractions;

namespace NexusMods.DataModel.SchemaVersions;

/// <summary>
/// Updates the state of a database and provides hooks for migrating schemas
/// and transforming data between versions.
/// </summary>
public class MigrationService
{
    private readonly ILogger<MigrationService> _logger;
    private readonly IConnection _connection;
    private readonly List<MigrationDefinition> _migrations;
    private readonly IServiceProvider _provider;

    /// <summary>
    /// DI Constructor
    /// </summary>
    public MigrationService(ILogger<MigrationService> logger, IConnection connection, IServiceProvider provider, IEnumerable<MigrationDefinition> migrations)
    {
        _logger = logger;
        _connection = connection;
        _provider = provider;
        _migrations = migrations.OrderBy(m => m.Id).ToList();
    }

    /// <summary>
    /// The numbers of the migrations this app knows.
    /// </summary>
    private ushort[] KnownIds => _migrations.Select(m => m.Id.Value).ToArray();

    /// <summary>
    /// Sets up a new database at the newest migration, without running any (the database's Rust side keeps the
    /// version and the log).
    /// </summary>
    public async Task<IDb> InitialSetup()
    {
        var result = await _connection.SetUpSchema(KnownIds);
        return result.Db;
    }

    /// <summary>
    /// Runs, in order, every migration newer than the database's schema version. Each migration's changes are
    /// committed together with its log item and the new version.
    /// </summary>
    public async Task MigrateAll()
    {
        var totalStopWatch = Stopwatch.StartNew();
        var plan = _connection.PlanMigrations(KnownIds);
        if (plan.Newer)
            _logger.LogWarning("The database is at schema version `{Version}`, newer than this app knows; it may not read everything in it", plan.Current);

        foreach (var id in plan.Pending)
        {
            var definition = _migrations.Single(m => m.Id.Value == id);
            var instance = (IMigration)_provider.GetRequiredService(definition.Type);

            _logger.LogInformation("Running Migration `{Id}: {Name}`", definition.Id, definition.Name);

            var prepareStopWatch = Stopwatch.StartNew();
            await instance.Prepare(_connection.Db);
            var prepareDuration = prepareStopWatch.Elapsed;

            var runStopWatch = Stopwatch.StartNew();

            switch (instance)
            {
                case IScanningMigration scanningMigration:
                {
                    // Rewriting keys in place can't share a transaction; the version moves right after.
                    await _connection.ScanUpdate(scanningMigration.Update);
                    using var tx = _connection.BeginTransaction();
                    await _connection.CommitMigration(tx, id);
                    break;
                }
                case ITransactionalMigration transactionalMigration:
                {
                    using var tx = _connection.BeginTransaction();
                    transactionalMigration.Migrate(tx, _connection.Db);
                    await _connection.CommitMigration(tx, id);
                    break;
                }
                default:
                    throw new NotImplementedException("No other migration types supported (yet)");
            }

            var runDuration = runStopWatch.Elapsed;
            var migrationDuration = prepareDuration + runDuration;

            _logger.LogDebug("Migration `{Id}: {Name}` took `{PrepareDuration}` ms to prepare, `{RunDuration}` ms to run for a total of `{MigrationDuration}` ms", definition.Id, definition.Name, prepareDuration.TotalMilliseconds, runDuration.TotalMilliseconds, migrationDuration.TotalMilliseconds);
        }

        var totalDuration = totalStopWatch.Elapsed;
        _logger.LogInformation("Ran `{Count}` migration(s) in `{Duration}` seconds", plan.Pending.Length, totalDuration.TotalSeconds);
    }
}
