using System;
using System.Buffers.Binary;
using JetBrains.Annotations;

namespace NexusMods.Native.Database;

/// <summary>
/// The observers of one connection's change feed: ranges of keys in one index, each under an id. The Rust database
/// works out which of them a transaction's changes reach (<see cref="NativeDatabase.Changes"/>). Use it from one
/// thread at a time.
/// </summary>
[PublicAPI]
public sealed unsafe class NativeObservers : IDisposable
{
    private LpObservers* _observers = NativeMethods.lp_observers_new();

    internal LpObservers* Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(_observers is null, this);
            return _observers;
        }
    }

    /// <summary>
    /// Watches the stored keys between <paramref name="from"/> and <paramref name="to"/>, both included, under
    /// <paramref name="id"/>.
    /// </summary>
    public void Add(ulong id, ReadOnlySpan<byte> from, ReadOnlySpan<byte> to)
    {
        fixed (byte* f = from)
        fixed (byte* t = to)
        {
            NativeMethods.lp_observers_add(Handle, id, f, (nuint)from.Length, t, (nuint)to.Length);
        }
    }

    /// <summary>
    /// Stops watching for <paramref name="id"/>.
    /// </summary>
    public void Remove(ulong id) => NativeMethods.lp_observers_remove(Handle, id);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_observers is null) return;
        NativeMethods.lp_observers_free(_observers);
        _observers = null;
    }
}

/// <summary>
/// What a change does.
/// </summary>
public enum NativeChangeKind : byte
{
    /// <summary>A datom was added.</summary>
    Add = 0,
    /// <summary>A datom was retracted.</summary>
    Remove = 1,
    /// <summary>A single value was replaced: <see cref="NativeChange.Datom"/> replaces <see cref="NativeChange.Previous"/>.</summary>
    Update = 2,
}

/// <summary>
/// One change of a transaction, by position in its datoms (transaction log order).
/// </summary>
public readonly record struct NativeChange(NativeChangeKind Kind, int Datom, int Previous);

/// <summary>
/// The changes of a transaction and the observers they reach.
/// </summary>
[PublicAPI]
public sealed class NativeChanges
{
    /// <summary>
    /// The changes, in the order of the transaction's datoms.
    /// </summary>
    public required NativeChange[] Changes { get; init; }

    /// <summary>
    /// For each observer reached: its id and the positions in <see cref="Changes"/> that reach it, in order.
    /// </summary>
    public required (ulong Id, int[] Changes)[] Observers { get; init; }

    internal static NativeChanges Read(ReadOnlySpan<byte> bytes)
    {
        var pos = 0;
        var count = (int)ReadU32(bytes, ref pos);
        var changes = new NativeChange[count];
        for (var i = 0; i < count; i++)
        {
            var kind = (NativeChangeKind)bytes[pos];
            pos += 1;
            var datom = (int)ReadU32(bytes, ref pos);
            var previous = ReadU32(bytes, ref pos);
            changes[i] = new NativeChange(kind, datom, previous == uint.MaxValue ? -1 : (int)previous);
        }

        var observerCount = (int)ReadU32(bytes, ref pos);
        var observers = new (ulong, int[])[observerCount];
        for (var i = 0; i < observerCount; i++)
        {
            var id = BinaryPrimitives.ReadUInt64LittleEndian(bytes[pos..]);
            pos += 8;
            var hits = new int[ReadU32(bytes, ref pos)];
            for (var j = 0; j < hits.Length; j++)
                hits[j] = (int)ReadU32(bytes, ref pos);
            observers[i] = (id, hits);
        }

        return new NativeChanges { Changes = changes, Observers = observers };
    }

    private static uint ReadU32(ReadOnlySpan<byte> bytes, ref int pos)
    {
        var value = BinaryPrimitives.ReadUInt32LittleEndian(bytes[pos..]);
        pos += 4;
        return value;
    }
}
