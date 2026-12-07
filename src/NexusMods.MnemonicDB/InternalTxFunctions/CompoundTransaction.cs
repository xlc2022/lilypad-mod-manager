using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.IndexSegments;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.MnemonicDB.Storage;

namespace NexusMods.MnemonicDB.InternalTxFunctions;

/// <summary>
/// A transaction that contains one or more user defined functions as well as an index segment
/// </summary>
internal sealed class CompoundTransaction : AInternalFn
{
    private readonly IndexSegment _segment;
    private readonly HashSet<ITxFunction> _userFunctions;

    /// <summary>
    /// A transaction that contains one or more user defined functions as well as an index segment
    /// </summary>
    public CompoundTransaction(IndexSegment segment, HashSet<ITxFunction> userFunctions)
    {
        _segment = segment;
        _userFunctions = userFunctions;
    }

    /// <summary>
    /// The connection to use for the transaction
    /// </summary>
    public required IConnection Connection { get; init; }

    /// <summary>
    /// The migration these changes belong to, if any: the store then also records it (see
    /// <see cref="DatomStore.LogMigration"/>).
    /// </summary>
    public ushort? MigrationId { get; init; }

    /// <inheritdoc />
    public override void Execute(DatomStore store)
    {
        using var builder = new IndexSegmentBuilder(store.AttributeCache);
        builder.Add(_segment);
        try
        {
            var db = store.CurrentSnapshot.MakeDb(store.AsOfTxId, store.AttributeCache, Connection);
            var tx = new InternalTransaction(db, builder);

            foreach (var fn in _userFunctions)
            {
                fn.Apply(tx, db);
            }
        }
        catch (Exception ex)
        {
            store.Logger.LogError(ex, "Failed to apply transaction functions");
            throw;
        }

        if (MigrationId is { } migrationId)
            store.LogMigration(builder.Build(), migrationId);
        else
            store.LogDatoms(builder.Build());
    }
}
