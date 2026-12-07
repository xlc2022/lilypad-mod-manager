using System;
using NexusMods.MnemonicDB.Abstractions;

namespace NexusMods.MnemonicDB.Storage;

/// <summary>
/// The history view of a snapshot (every datom, current and past, with the retractions) or its view as of a
/// transaction. The Rust database merges the current and history indexes and drops what was not true at that
/// transaction; see <c>native/lilypad_db/src/view.rs</c>.
/// </summary>
internal sealed class ViewSnapshot : ADatomsIndex<NativeIterator>, ISnapshot
{
    private readonly Snapshot _inner;
    private readonly bool _history;
    private readonly TxId _asOf;

    private ViewSnapshot(Snapshot inner, bool history, TxId asOf, AttributeCache attributeCache) : base(attributeCache)
    {
        _inner = inner;
        _history = history;
        _asOf = asOf;
    }

    /// <summary>
    /// Every datom of <paramref name="inner"/>, current and past, with the retractions.
    /// </summary>
    public static ViewSnapshot History(Snapshot inner, AttributeCache attributeCache) => new(inner, true, TxId.MinValue, attributeCache);

    /// <summary>
    /// The database as it was right after <paramref name="asOf"/>.
    /// </summary>
    public static ViewSnapshot AsOf(Snapshot inner, TxId asOf, AttributeCache attributeCache) => new(inner, false, asOf, attributeCache);

    public IDb MakeDb(TxId txId, AttributeCache cache, IConnection? connection = null)
    {
        return new Db<ViewSnapshot, NativeIterator>(this, txId, cache, connection);
    }

    public bool TryGetMaxIdInPartition(PartitionId partitionId, out EntityId id)
    {
        throw new NotSupportedException();
    }

    public override NativeIterator GetRefDatomEnumerator(bool totalOrder = false)
    {
        return new NativeIterator(_inner.Native.OpenViewCursor(_history, _asOf.Value), isView: true);
    }
}
