using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.IndexSegments;
using NexusMods.Native.Database;

namespace NexusMods.MnemonicDB.Storage;

/// <summary>
/// A read view of the Rust database as of one transaction.
/// </summary>
internal sealed class Snapshot : ADatomsIndex<NativeIterator>, IRefDatomEnumeratorFactory<NativeIterator>, ISnapshot
{
    private readonly NativeSnapshot _native;

    public Snapshot(NativeSnapshot native, AttributeCache attributeCache) : base(attributeCache)
    {
        _native = native;
    }

    /// <summary>
    /// The last transaction this snapshot includes.
    /// </summary>
    public ulong TxId => _native.TxId;

    /// <summary>
    /// The Rust snapshot.
    /// </summary>
    public NativeSnapshot Native => _native;

    public IDb MakeDb(TxId txId, AttributeCache attributeCache, IConnection? connection = null)
    {
        return new Db<Snapshot, NativeIterator>(this, txId, attributeCache, connection);
    }

    public bool TryGetMaxIdInPartition(PartitionId partitionId, out EntityId id)
    {
        if (_native.TryGetMaxId(partitionId.Value, out var max))
        {
            id = EntityId.From(max);
            return true;
        }

        id = partitionId.MinValue;
        return false;
    }

    public override NativeIterator GetRefDatomEnumerator(bool totalOrdered = false)
    {
        return new NativeIterator(_native.OpenCursor());
    }
}
