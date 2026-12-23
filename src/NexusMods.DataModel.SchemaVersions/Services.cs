using Microsoft.Extensions.DependencyInjection;
using NexusMods.DataModel.SchemaVersions.Migrations;

namespace NexusMods.DataModel.SchemaVersions;

public static class Services
{
    public static IServiceCollection AddMigrations(this IServiceCollection services)
    {
        services.AddSchemaVersionModel();
        services.AddMigrationLogItemModel();
        services.AddTransient<MigrationService>();

        // Lilypad's own migrations, numbered from `_0001_` in the `Migrations` folder.
        services.AddMigration<_0001_AddMissingLoadoutGameVersion>();
        services.AddMigration<_0002_RepairLibraryFiles>();
        services.AddMigration<_0003_DropSavesAndSettings>();
        return services;
    }

    /// <summary>
    /// Add a migration to the DI container
    /// </summary>
    public static IServiceCollection AddMigration<T>(this IServiceCollection services) where T : IMigration
    {
        return services.AddSingleton<MigrationDefinition>(_ => new MigrationDefinition(T.IdAndName.Id, T.IdAndName.Name, typeof(T)))
            // Transient so that migrations can store data locally
            .AddTransient(typeof(T));
    }
}
