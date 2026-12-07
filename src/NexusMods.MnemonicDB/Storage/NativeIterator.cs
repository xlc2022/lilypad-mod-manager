using System;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.Internals;
using NexusMods.Native.Database;

namespace NexusMods.MnemonicDB.Storage;

/// <summary>
/// A datom enumerator over a cursor of the Rust database. The slice descriptor moves the cursor (seek, next,
/// previous) and decides when to stop, as it did with RocksDB iterators. On a history or as-of view the cursor
/// merges the current and history variants of an index: the descriptor seeks in the current variant, and each datom
/// is checked against the variant it came from.
/// </summary>
internal unsafe struct NativeIterator : ILowLevelIterator, IRefDatomPeekingEnumerator
{
    private readonly NativeCursor _cursor;
    private readonly bool _isView;
    private bool _started;
    private Ptr _key;
    private Ptr _extra;

    public NativeIterator(NativeCursor cursor, bool isView = false)
    {
        _cursor = cursor;
        _isView = isView;
        _started = false;
    }

    public void Dispose() => _cursor.Dispose();

    public bool MoveNext<TSliceDescriptor>(TSliceDescriptor descriptor, bool useHistory = false)
        where TSliceDescriptor : ISliceDescriptor, allows ref struct
    {
        if (!_started)
        {
            descriptor.Reset(this, !_isView && useHistory);
            _started = true;
        }
        else
        {
            descriptor.MoveNext(this);
        }

        if (!_cursor.TryGetCurrent(out var key, out var keyLength, out var extra, out var extraLength))
            return false;

        _key = new Ptr(key, keyLength);
        _extra = new Ptr(extra, extraLength);
        if (_isView)
            return descriptor.ShouldContinue(_key.Span, KeyPrefix.Index.IsHistory());
        return descriptor.ShouldContinue(_key.Span, useHistory);
    }

    public KeyPrefix KeyPrefix => _key.Read<KeyPrefix>(0);
    public Ptr Current => _key;
    public Ptr ValueSpan => _key.SliceFast(KeyPrefix.Size);
    public Ptr ExtraValueSpan => _extra;

    public bool TryGetRetractionId(out TxId id) => throw new NotSupportedException();

    public void SeekTo(scoped ReadOnlySpan<byte> span) => _cursor.Seek(span);

    public void SeekToPrev(scoped ReadOnlySpan<byte> span) => _cursor.SeekPrev(span);

    public void Next() => _cursor.Next();

    public void Prev() => _cursor.Prev();
}
