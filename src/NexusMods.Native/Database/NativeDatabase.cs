using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using JetBrains.Annotations;

namespace NexusMods.Native.Database;

/// <summary>
/// The result of a transaction: its id and the id each temporary entity id became.
/// </summary>
[PublicAPI]
public readonly record struct NativeTxResult(ulong TxId, (ulong TempId, ulong NewId)[] Remaps);

/// <summary>
/// A unique attribute would have held the same value on two entities.
/// </summary>
[PublicAPI]
public sealed class NativeUniqueConstraintException(ushort attribute, byte[] value)
    : Exception($"Unique constraint violated for attribute {attribute}")
{
    /// <summary>The attribute id.</summary>
    public ushort Attribute { get; } = attribute;

    /// <summary>The value bytes.</summary>
    public byte[] Value { get; } = value;
}

/// <summary>
/// What a scan update does with one datom.
/// </summary>
[PublicAPI]
public enum NativeScanAction : byte
{
    /// <summary>Keep the datom.</summary>
    Keep = 0,
    /// <summary>Replace the datom with the bytes written to the buffer.</summary>
    Replace = 1,
    /// <summary>Delete the datom.</summary>
    Delete = 2,
}

/// <summary>
/// Decides what a scan update does with one stored datom (its 16-byte prefix and its value). For
/// <see cref="NativeScanAction.Replace"/> the new datom (prefix and value) is written to <paramref name="replacement"/>.
/// </summary>
[PublicAPI]
public delegate NativeScanAction NativeScanFunction(ReadOnlySpan<byte> datom, IBufferWriter<byte> replacement);

/// <summary>
/// The datom database of the Rust library (<c>native/lilypad_db</c>), through <c>lp_db_*</c>. See
/// <c>docs/agents/mnemonicdb-port.md</c>.
/// </summary>
/// <remarks>
/// Datoms cross in the <c>IndexSegment</c> layout of MnemonicDB. All methods may be called from any thread; the
/// database orders writes itself.
/// </remarks>
[PublicAPI]
public sealed unsafe class NativeDatabase : IDisposable
{
    private const int Ok = 0;
    private const int Unique = 4;

    private LpDb* _db;
    private GCHandle _clock;
    // Weak: a snapshot nobody uses any more is freed by its finalizer.
    private readonly ConditionalWeakTable<NativeSnapshot, object?> _snapshots = new();

    private NativeDatabase(LpDb* db, GCHandle clock)
    {
        _db = db;
        _clock = clock;
    }

    /// <summary>
    /// Opens or creates the database file at <paramref name="path"/>, or an in-memory database when it is null.
    /// </summary>
    /// <param name="path">The database file.</param>
    /// <param name="durable">Wait for each transaction to reach the disk before it returns.</param>
    /// <param name="clock">The current time as UTC ticks, written as each transaction's timestamp.</param>
    public static NativeDatabase Open(string? path, bool durable, Func<long> clock)
    {
        var clockHandle = GCHandle.Alloc(clock);
        var pathBytes = path is null ? [] : Encoding.UTF8.GetBytes(path);
        LpDb* db = null;
        LpBuffer output;
        int code;
        fixed (byte* p = pathBytes)
        {
            code = NativeMethods.lp_db_open(p, (nuint)pathBytes.Length, durable ? (byte)1 : (byte)0, &OnClock,
                (void*)GCHandle.ToIntPtr(clockHandle), &db, &output);
        }

        try
        {
            Check(code, output);
        }
        catch
        {
            clockHandle.Free();
            throw;
        }

        return new NativeDatabase(db, clockHandle);
    }

    internal LpDb* Pointer => Handle;

    private LpDb* Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(_db is null, this);
            return _db;
        }
    }

    /// <summary>
    /// The id of the last committed transaction.
    /// </summary>
    public ulong LastTx => NativeMethods.lp_db_last_tx(Handle);

    /// <summary>
    /// A read view of the database as of its last transaction.
    /// </summary>
    public NativeSnapshot Snapshot()
    {
        LpSnapshot* snapshot = null;
        LpBuffer output;
        var code = NativeMethods.lp_db_snapshot(Handle, &snapshot, &output);
        Check(code, output);
        var result = new NativeSnapshot(snapshot, this);
        _snapshots.AddOrUpdate(result, null);
        return result;
    }

    internal void Forget(NativeSnapshot snapshot) => _snapshots.Remove(snapshot);

    /// <summary>
    /// The changes transaction <paramref name="txId"/> made, read from <paramref name="snapshot"/>, and which of
    /// <paramref name="observers"/> they reach.
    /// </summary>
    public NativeChanges Changes(NativeObservers observers, NativeSnapshot snapshot, ulong txId)
    {
        LpBuffer output;
        var code = NativeMethods.lp_observers_changes(observers.Handle, Handle, snapshot.Pointer, txId, &output);
        GC.KeepAlive(snapshot);
        return NativeChanges.Read(Check(code, output));
    }

    /// <summary>
    /// Commits <paramref name="count"/> datoms in the <c>IndexSegment</c> layout.
    /// </summary>
    /// <exception cref="NativeUniqueConstraintException">A unique value would be held twice.</exception>
    public NativeTxResult Transact(ReadOnlySpan<byte> segment, int count)
    {
        LpBuffer output;
        int code;
        fixed (byte* data = segment)
        {
            code = NativeMethods.lp_db_transact(Handle, data, (nuint)segment.Length, checked((uint)count), &output);
        }

        return ReadTxResult(Check(code, output));
    }

    /// <summary>
    /// The schema version and which of the <paramref name="known"/> migration numbers are due, in order.
    /// </summary>
    public NativeMigrationPlan MigrationPlan(ReadOnlySpan<ushort> known)
    {
        LpBuffer output;
        int code;
        fixed (ushort* p = known)
        {
            code = NativeMethods.lp_db_migration_plan(Handle, p, (nuint)known.Length, &output);
        }

        var bytes = Check(code, output);
        var count = BitConverter.ToInt32(bytes, 3);
        var pending = new ushort[count];
        for (var i = 0; i < count; i++)
            pending[i] = BitConverter.ToUInt16(bytes, 7 + i * 2);
        return new NativeMigrationPlan(BitConverter.ToUInt16(bytes, 0), pending, bytes[2] != 0);
    }

    /// <summary>
    /// Sets up a new database at the newest of the <paramref name="known"/> migrations, logging each as not run.
    /// </summary>
    public NativeTxResult InitialSchema(ReadOnlySpan<ushort> known)
    {
        LpBuffer output;
        int code;
        fixed (ushort* p = known)
        {
            code = NativeMethods.lp_db_initial_schema(Handle, p, (nuint)known.Length, &output);
        }

        return ReadTxResult(Check(code, output));
    }

    /// <summary>
    /// Commits the changes of a migration with its log item and the new schema version, in one transaction.
    /// </summary>
    public NativeTxResult TransactMigration(ReadOnlySpan<byte> segment, int count, ushort migration)
    {
        LpBuffer output;
        int code;
        fixed (byte* data = segment)
        {
            code = NativeMethods.lp_db_transact_migration(Handle, data, (nuint)segment.Length, checked((uint)count), migration, &output);
        }

        return ReadTxResult(Check(code, output));
    }

    /// <summary>
    /// Removes entities and every trace of them (history and transaction log included).
    /// </summary>
    public NativeTxResult Excise(ReadOnlySpan<ulong> ids)
    {
        LpBuffer output;
        int code;
        fixed (ulong* p = ids)
        {
            code = NativeMethods.lp_db_excise(Handle, p, (nuint)ids.Length, &output);
        }

        return ReadTxResult(Check(code, output));
    }

    /// <summary>
    /// Brings the stored attribute definitions in line with the declared ones. Returns null when nothing changed.
    /// </summary>
    /// <param name="definitions">
    /// For each attribute: <c>[u16 symbol length][UTF-8 Namespace/Name][u8 value tag][u8 indexed flags][u8 many]
    /// [u8 no history][u8 optional]</c>.
    /// </param>
    public NativeTxResult? Migrate(ReadOnlySpan<byte> definitions)
    {
        LpBuffer output;
        int code;
        fixed (byte* p = definitions)
        {
            code = NativeMethods.lp_db_migrate(Handle, p, (nuint)definitions.Length, &output);
        }

        var bytes = Check(code, output);
        return bytes[0] == 0 ? null : ReadTxResult(bytes.AsSpan(1));
    }

    /// <summary>
    /// Rewrites or deletes stored datoms of every index in place, without a new transaction. Returns whether
    /// anything changed. If <paramref name="function"/> throws, nothing changes and the exception is rethrown.
    /// </summary>
    public bool ScanUpdate(NativeScanFunction function)
    {
        var state = new ScanState(function);
        var handle = GCHandle.Alloc(state);
        try
        {
            LpBuffer output;
            var code = NativeMethods.lp_db_scan_update(Handle, &OnScan, (void*)GCHandle.ToIntPtr(handle), &output);
            if (state.Failure is not null)
            {
                NativeMethods.lp_buffer_free(output);
                throw new InvalidOperationException("The scan update function failed", state.Failure);
            }

            return Check(code, output)[0] != 0;
        }
        finally
        {
            handle.Free();
            state.Dispose();
        }
    }

    /// <summary>
    /// Writes the whole database to <paramref name="stream"/> in MnemonicDB's export format. Returns the number of
    /// datoms written.
    /// </summary>
    public ulong Export(Stream stream)
    {
        var state = new StreamState(stream);
        var handle = GCHandle.Alloc(state);
        try
        {
            LpBuffer output;
            var code = NativeMethods.lp_db_export(Handle, &OnWrite, (void*)GCHandle.ToIntPtr(handle), &output);
            if (state.Failure is not null)
            {
                NativeMethods.lp_buffer_free(output);
                throw new IOException("Writing the database export failed", state.Failure);
            }

            return BitConverter.ToUInt64(Check(code, output));
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// Replaces the whole database with an export read from <paramref name="stream"/>. Returns the number of datoms
    /// read.
    /// </summary>
    public ulong Import(Stream stream)
    {
        var state = new StreamState(stream);
        var handle = GCHandle.Alloc(state);
        try
        {
            LpBuffer output;
            var code = NativeMethods.lp_db_import(Handle, &OnRead, (void*)GCHandle.ToIntPtr(handle), &output);
            if (state.Failure is not null)
            {
                NativeMethods.lp_buffer_free(output);
                throw new IOException("Reading the database export failed", state.Failure);
            }

            return BitConverter.ToUInt64(Check(code, output));
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// Closes the database. With <paramref name="compact"/>, first frees every snapshot this database handed out
    /// and gives back the space of freed pages; returns why compacting was skipped, or null.
    /// </summary>
    public string? Close(bool compact)
    {
        if (_db is null) return null;
        foreach (var (snapshot, _) in _snapshots.ToArray())
            snapshot.Dispose();

        var db = _db;
        _db = null;
        LpBuffer output;
        var code = NativeMethods.lp_db_close(db, compact ? (byte)1 : (byte)0, &output);
        if (_clock.IsAllocated) _clock.Free();
        var message = TakeBytes(output);
        return code == Ok ? null : Encoding.UTF8.GetString(message);
    }

    /// <inheritdoc />
    public void Dispose() => Close(compact: false);

    private static NativeTxResult ReadTxResult(ReadOnlySpan<byte> bytes)
    {
        var txId = BitConverter.ToUInt64(bytes);
        var count = BitConverter.ToInt32(bytes[8..]);
        var remaps = new (ulong, ulong)[count];
        var pairs = MemoryMarshal.Cast<byte, ulong>(bytes.Slice(12, count * 16));
        for (var i = 0; i < count; i++)
            remaps[i] = (pairs[i * 2], pairs[i * 2 + 1]);
        return new NativeTxResult(txId, remaps);
    }

    internal static byte[] TakeBytes(LpBuffer output)
    {
        try
        {
            return output.ptr is null ? [] : new ReadOnlySpan<byte>(output.ptr, checked((int)output.len)).ToArray();
        }
        finally
        {
            NativeMethods.lp_buffer_free(output);
        }
    }

    private static byte[] Check(int code, LpBuffer output)
    {
        var bytes = TakeBytes(output);
        return code switch
        {
            Ok => bytes,
            Unique => throw new NativeUniqueConstraintException(BitConverter.ToUInt16(bytes), bytes[2..]),
            _ => throw new NativeCallException(Encoding.UTF8.GetString(bytes)),
        };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long OnClock(void* context)
    {
        try
        {
            return ((Func<long>)GCHandle.FromIntPtr((nint)context).Target!)();
        }
        catch
        {
            return DateTimeOffset.UtcNow.UtcTicks;
        }
    }

    private sealed class ScanState(NativeScanFunction function) : IDisposable
    {
        public readonly NativeScanFunction Function = function;
        public readonly ArrayBufferWriter<byte> Writer = new();
        public Exception? Failure;
        public byte* Replacement;
        public int ReplacementCapacity;

        public void Dispose()
        {
            if (Replacement is not null) NativeMemory.Free(Replacement);
            Replacement = null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte OnScan(void* context, byte* datom, nuint length, byte** replacement, nuint* replacementLength)
    {
        var state = (ScanState)GCHandle.FromIntPtr((nint)context).Target!;
        try
        {
            state.Writer.ResetWrittenCount();
            var action = state.Function(new ReadOnlySpan<byte>(datom, checked((int)length)), state.Writer);
            if (action != NativeScanAction.Replace) return (byte)action;

            var written = state.Writer.WrittenSpan;
            if (written.Length > state.ReplacementCapacity)
            {
                if (state.Replacement is not null) NativeMemory.Free(state.Replacement);
                state.Replacement = (byte*)NativeMemory.Alloc((nuint)written.Length);
                state.ReplacementCapacity = written.Length;
            }

            written.CopyTo(new Span<byte>(state.Replacement, written.Length));
            *replacement = state.Replacement;
            *replacementLength = (nuint)written.Length;
            return (byte)NativeScanAction.Replace;
        }
        catch (Exception e)
        {
            state.Failure = e;
            return 3;
        }
    }

    private sealed class StreamState(Stream stream)
    {
        public readonly Stream Stream = stream;
        public Exception? Failure;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnWrite(void* context, byte* data, nuint length)
    {
        var state = (StreamState)GCHandle.FromIntPtr((nint)context).Target!;
        try
        {
            state.Stream.Write(new ReadOnlySpan<byte>(data, checked((int)length)));
            return 0;
        }
        catch (Exception e)
        {
            state.Failure = e;
            return 1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint OnRead(void* context, byte* buffer, nuint length)
    {
        var state = (StreamState)GCHandle.FromIntPtr((nint)context).Target!;
        try
        {
            return state.Stream.Read(new Span<byte>(buffer, (int)Math.Min(length, int.MaxValue)));
        }
        catch (Exception e)
        {
            state.Failure = e;
            return -1;
        }
    }
}

/// <summary>
/// A read view of a <see cref="NativeDatabase"/> as of one transaction. Free it with <see cref="Dispose"/>; the
/// finalizer frees it otherwise. Cursors opened on it stay usable after it is freed.
/// </summary>
[PublicAPI]
public sealed unsafe class NativeSnapshot : IDisposable
{
    private LpSnapshot* _snapshot;
    private readonly NativeDatabase _owner;
    private readonly Lock _lock = new();

    internal NativeSnapshot(LpSnapshot* snapshot, NativeDatabase owner)
    {
        _snapshot = snapshot;
        _owner = owner;
        TxId = NativeMethods.lp_snapshot_tx(snapshot);
    }

    /// <summary>
    /// The transaction this snapshot shows the database as of.
    /// </summary>
    public ulong TxId { get; }

    /// <summary>
    /// The largest entity id in a partition (from the current and history indexes), if the partition has any.
    /// </summary>
    public bool TryGetMaxId(byte partition, out ulong id)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_snapshot is null, this);
            ulong found;
            var code = NativeMethods.lp_snapshot_max_id(_snapshot, partition, &found);
            if (code < 0) throw new NativeCallException("Reading the database failed");
            id = code == 1 ? found : 0;
            return code == 1;
        }
    }

    internal LpSnapshot* Pointer
    {
        get
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_snapshot is null, this);
                return _snapshot;
            }
        }
    }

    /// <summary>
    /// Opens a cursor on this snapshot. Dispose it when done.
    /// </summary>
    public NativeCursor OpenCursor()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_snapshot is null, this);
            return new NativeCursor(NativeMethods.lp_cursor_new(_snapshot));
        }
    }

    /// <summary>
    /// Opens a cursor on the history view of this snapshot (every datom, current and past, with the retractions),
    /// or on its view as of transaction <paramref name="asOfTx"/>. It moves forwards after
    /// <see cref="NativeCursor.Seek"/> and backwards after <see cref="NativeCursor.SeekPrev"/>. Dispose it when done.
    /// </summary>
    public NativeCursor OpenViewCursor(bool history, ulong asOfTx)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_snapshot is null, this);
            // LP_VIEW_HISTORY = 0, LP_VIEW_AS_OF = 1 (lilypad_core/src/db.rs)
            var mode = history ? (byte)0 : (byte)1;
            return new NativeCursor(NativeMethods.lp_cursor_new_view(_snapshot, mode, asOfTx));
        }
    }

    private void Free()
    {
        lock (_lock)
        {
            if (_snapshot is null) return;
            NativeMethods.lp_snapshot_free(_snapshot);
            _snapshot = null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Free();
        _owner.Forget(this);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Frees the native snapshot.
    /// </summary>
    ~NativeSnapshot() => Free();
}

/// <summary>
/// A read position in a <see cref="NativeSnapshot"/>, moved like a RocksDB iterator. The spans it hands out stay
/// valid until it moves again or is disposed. Copies of this struct share the same position; dispose only one.
/// </summary>
[PublicAPI]
public readonly unsafe struct NativeCursor : IDisposable
{
    private readonly LpCursor* _cursor;

    internal NativeCursor(LpCursor* cursor) => _cursor = cursor;

    /// <summary>
    /// Moves to the first datom at or after <paramref name="key"/>; returns whether it is on a datom.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Seek(ReadOnlySpan<byte> key)
    {
        fixed (byte* k = key)
        {
            return Moved(NativeMethods.lp_cursor_seek(_cursor, k, (nuint)key.Length, null));
        }
    }

    /// <summary>
    /// Moves to the last datom before <paramref name="key"/>; returns whether it is on a datom.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool SeekPrev(ReadOnlySpan<byte> key)
    {
        fixed (byte* k = key)
        {
            return Moved(NativeMethods.lp_cursor_seek_prev(_cursor, k, (nuint)key.Length, null));
        }
    }

    /// <summary>
    /// Moves to the next datom; returns whether it is on a datom.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Next() => Moved(NativeMethods.lp_cursor_next(_cursor, null));

    /// <summary>
    /// Moves to the previous datom; returns whether it is on a datom.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Prev() => Moved(NativeMethods.lp_cursor_prev(_cursor, null));

    /// <summary>
    /// The datom under the cursor: the stored key (prefix and value, or only the hash of a hashed blob) and the rest
    /// of a hashed blob (else empty). Returns false when the cursor is not on a datom.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetCurrent(out byte* key, out int keyLength, out byte* extra, out int extraLength)
    {
        LpDatomView view;
        if (NativeMethods.lp_cursor_current(_cursor, &view) == 0)
        {
            key = extra = null;
            keyLength = extraLength = 0;
            return false;
        }

        key = view.key;
        keyLength = (int)view.key_len;
        extra = view.extra;
        extraLength = (int)view.extra_len;
        return true;
    }

    private bool Moved(int code)
    {
        if (code >= 0) return code == 1;
        LpBuffer output;
        NativeMethods.lp_cursor_error(_cursor, &output);
        throw new NativeCallException(Encoding.UTF8.GetString(NativeDatabase.TakeBytes(output)));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_cursor is not null) NativeMethods.lp_cursor_free(_cursor);
    }
}

/// <summary>
/// The schema version of a database, the migrations it still needs, and whether a newer app made it.
/// </summary>
public sealed record NativeMigrationPlan(ushort Current, ushort[] Pending, bool Newer);
