using System.Collections.Frozen;
using System.Diagnostics;
using FomodInstaller.Interface;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers.Conflicts;
using NexusMods.HyperDuck;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.MnemonicDB.Abstractions.IndexSegments;
using NexusMods.MnemonicDB.Abstractions.Query;
using NexusMods.MnemonicDB.Abstractions.ValueSerializers;
using NexusMods.Sdk.Loadouts;
using GameInstallMetadata = NexusMods.Sdk.Games.GameInstallMetadata;

namespace NexusMods.DataModel.Undo;

/// <summary>
/// Service for undoing loadout changes, getting restore points, etc. 
/// </summary>
public class UndoService
{
    private readonly IConnection _conn;

    /// <summary>
    /// DI constructor 
    /// </summary>
    /// <param name="connection"></param>
    public UndoService(IConnection connection)
    {
        _conn = connection;
    }

    /// <summary>
    /// Get a query of all the valid restore points (revisions) for the given loadout.
    /// </summary>
    public List<LoadoutRevisionWithStats> RevisionsFor(EntityId loadout)
    {
        var revisions = _conn.Query<(EntityId TxId, DateTimeOffset Timestamp)>($"SELECT Id, Timestamp FROM undo.LoadoutRevisionsWithMetadata({_conn}, {loadout})")
            .Select(row => LoadoutStats(_conn, new LoadoutRevision(loadout, row.TxId, row.Timestamp)))
            .ToList();
        return revisions;
    }
    
    /// <summary>
    /// This will be expanded in the future to diff loadout states, but for now just grab the mod count
    /// </summary>
    private static LoadoutRevisionWithStats LoadoutStats(IConnection conn, LoadoutRevision revision)
    {
        var newDb = conn.AsOf(TxId.From(revision.TxEntity.Value));
        var result = newDb.Connection.Query<long>($"SELECT COUNT(*) FROM mdb_LibraryLinkedLoadoutItem(Db=>{newDb}) WHERE Loadout = {revision.EntityId}").First();
        return new LoadoutRevisionWithStats(revision, (int)result); 
    }
    
    /// <summary>
    /// Attributes to ignore when undoing loadouts. Any of these attributes will not be reverted, and the entities pointed to
    /// in the E or V parts of the datom will not be traversed during the revert process.
    /// </summary>
    private static readonly IAttribute[] IgnoreAttributes =
    [
        GameInstallMetadata.LastSyncedLoadoutId,
        GameInstallMetadata.LastSyncedLoadoutTransactionId,
        DiskStateEntry.GameId,
        Loadout.LastAppliedDateTime,
        ManagedCollectionLoadoutGroup.Collection,
    ];

    /// <summary>
    /// The attributes that say which loadout an entity belongs to.
    /// </summary>
    private static readonly IAttribute[] LoadoutAttributes =
    [
        LoadoutItem.LoadoutId,
        LoadoutItemGroupPriority.LoadoutId,
        SortOrder.LoadoutId,
    ];

    /// <summary>
    /// Reverts the given loadout to the given revision.
    /// </summary>
    /// <remarks>
    /// Changes the loadout and what belongs to it: everything that refers to the loadout or to one of its parts. What
    /// the loadout itself refers to (the library, the game installation) is shared with other loadouts. It stays as it
    /// is, except that entities the reverted loadout needs and that were deleted since then are restored.
    /// </remarks>
    public async Task RevertTo(LoadoutRevision revisionRevision)
    {
        var currentDb = _conn.Db;
        var revertDb = _conn.AsOf(TxId.From(revisionRevision.TxEntity.Value));
        var ignoreAttrs = IgnoreAttributes.Select(a => currentDb.AttributeCache.GetAttributeId(a.Id)).ToFrozenSet();
        var toProcess = new HashSet<EntityId>();
        toProcess.Add(revisionRevision.EntityId);

        var tx = _conn.BeginTransaction();
        var processed = new HashSet<EntityId>();
        var restored = new HashSet<EntityId>();
        var loadoutAttributes = LoadoutAttributes.Select(a => currentDb.AttributeCache.GetAttributeId(a.Id)).ToFrozenSet();
        Func<EntityId, bool> belongsToOther = entity => BelongsToOtherLoadout(currentDb, entity) || BelongsToOtherLoadout(revertDb, entity);
        
        while (toProcess.Count > 0)
        {
            var current = toProcess.First();
            toProcess.Remove(current);

            // Skip if the entity has already been processed
            if (!processed.Add(current))
                continue;
            
            // Skip if the entity is a transaction entity
            if (current.Partition == PartitionId.Transactions)
                continue;


            var desiredState = revertDb.Datoms(current);
            var currentState = currentDb.Datoms(current);


            CompareEntities(current, currentState, desiredState, tx, ignoreAttrs);
            AddDeletedReferences(currentDb, revertDb, desiredState, ignoreAttrs, processed, toProcess, restored);
            AddBackReferences(currentDb, revertDb, current, ignoreAttrs, processed, toProcess, restored, belongsToOther);
        }

        // Mark the transaction as a snapshot
        tx.Add(EntityId.From(TxId.Tmp.Value), LoadoutSnapshot.Snapshot, revisionRevision.EntityId);

        await tx.Commit();
        return;

        bool BelongsToOtherLoadout(IDb db, EntityId entity) => db.Datoms(entity).Any(datom =>
            loadoutAttributes.Contains(datom.A) && EntityIdSerializer.Read(datom.ValueSpan) != revisionRevision.EntityId);
    }

    /// <summary>
    /// Finds entities that the reverted state refers to and that don't exist any more.
    /// </summary>
    private static void AddDeletedReferences(IDb currentDb, IDb revertDb, EntitySegment desiredState, FrozenSet<AttributeId> ignoreAttrs, HashSet<EntityId> processed, HashSet<EntityId> toProcess, HashSet<EntityId> restored)
    {
        foreach (var datom in desiredState.GetAVEnumerable())
        {
            if (datom.ValueType != ValueTag.Reference || ignoreAttrs.Contains(datom.A))
                continue;

            var value = EntityIdSerializer.Read(datom.Value.Span);
            if (processed.Contains(value) || value.Partition == PartitionId.Transactions)
                continue;

            if (currentDb.Datoms(value).Count != 0 || revertDb.Datoms(value).Count == 0)
                continue;

            restored.Add(value);
            toProcess.Add(value);
        }
    }

    private static void AddBackReferences(IDb currentDb, IDb revertDb, EntityId current, FrozenSet<AttributeId> ignoreAttrs, HashSet<EntityId> processed, HashSet<EntityId> toProcess, HashSet<EntityId> restored, Func<EntityId, bool> belongsToOtherLoadout)
    {
        foreach (var db in new[] { currentDb, revertDb })
        {
            foreach (var datom in db.Datoms(SliceDescriptor.CreateReferenceTo(current)))
            {
                if (ignoreAttrs.Contains(datom.A) || processed.Contains(datom.E) || datom.E.Partition == PartitionId.Transactions)
                    continue;

                if (belongsToOtherLoadout(datom.E))
                    continue;

                if (restored.Contains(current))
                {
                    // Only what was deleted together with it, such as the files of an archive in the library
                    if (currentDb.Datoms(datom.E).Count != 0) continue;
                    restored.Add(datom.E);
                }

                toProcess.Add(datom.E);
            }
        }
    }

    private static void CompareEntities(EntityId current, EntitySegment currentState, EntitySegment desiredState, ITransaction tx, FrozenSet<AttributeId> ignoreAttrs)
    {
        
        foreach (var avData in currentState.GetAVEnumerable())
        {
            if (ignoreAttrs.Contains(avData.A))
                continue;
            
            if (!desiredState.Contains(avData)) 
                tx.Add(current, avData.A, avData.ValueType, avData.Value.Span, true);
        }

        foreach (var datom in desiredState.GetAVEnumerable())
        {
            if (ignoreAttrs.Contains(datom.A))
                continue;
            
            if (!currentState.Contains(datom)) 
                tx.Add(current, datom.A, datom.ValueType, datom.Value.Span);
        }
    }
}
