using NexusMods.MnemonicDB.Abstractions.IndexSegments;
using NexusMods.MnemonicDB.Storage;

namespace NexusMods.MnemonicDB.InternalTxFunctions;

/// <summary>
/// The changes of one migration, committed with its log item and the new schema version.
/// </summary>
internal sealed class SchemaMigration(IndexSegment segment, ushort migrationId) : AInternalFn
{
    public override void Execute(DatomStore store) => store.LogMigration(segment, migrationId);
}

/// <summary>
/// Sets up the schema version of a new database.
/// </summary>
internal sealed class SchemaSetup(ushort[] known) : AInternalFn
{
    public override void Execute(DatomStore store) => store.SetUpSchema(known);
}
