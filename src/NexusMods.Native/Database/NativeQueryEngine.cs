using System;
using System.Text;
using JetBrains.Annotations;

namespace NexusMods.Native.Database;

/// <summary>
/// The database's DuckDB table functions (<c>mdb_Datoms</c> and one per model), implemented in Rust
/// (<c>native/lilypad_core/src/query.rs</c>). DuckDB stays loaded by the .NET side: the engine calls the DuckDB C
/// API through addresses looked up in that same library.
/// </summary>
[PublicAPI]
public sealed unsafe class NativeQueryEngine : IDisposable
{
    private LpQueryEngine* _engine;

    private NativeQueryEngine(LpQueryEngine* engine) => _engine = engine;

    private LpQueryEngine* Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(_engine is null, this);
            return _engine;
        }
    }

    /// <summary>
    /// Makes an engine. <paramref name="resolveDuckDbFunction"/> gives the address of a DuckDB C API function by
    /// name; <paramref name="configJson"/> says what to offer (see <c>Config</c> in <c>query.rs</c>).
    /// </summary>
    public static NativeQueryEngine Create(Func<string, nint> resolveDuckDbFunction, ReadOnlySpan<byte> configJson)
    {
        LpBuffer output;
        var code = NativeMethods.lp_query_duckdb_symbols(&output);
        var names = Encoding.UTF8.GetString(Check(code, output)).Split('\n');
        var addresses = new nint[names.Length];
        for (var i = 0; i < names.Length; i++)
            addresses[i] = resolveDuckDbFunction(names[i]);

        LpQueryEngine* engine = null;
        fixed (nint* a = addresses)
        fixed (byte* c = configJson)
        {
            code = NativeMethods.lp_query_engine_new((void**)a, (nuint)addresses.Length, c, (nuint)configJson.Length, &engine, &output);
        }

        Check(code, output);
        return new NativeQueryEngine(engine);
    }

    /// <summary>
    /// Registers the table functions on a DuckDB connection (a raw <c>duckdb_connection</c>).
    /// </summary>
    public void Register(nint duckDbConnection)
    {
        LpBuffer output;
        var code = NativeMethods.lp_query_engine_register(Handle, (void*)duckDbConnection, &output);
        Check(code, output);
    }

    /// <summary>
    /// Makes <paramref name="database"/> readable by the functions under <paramref name="id"/> (the low 16 bits
    /// of their <c>Db</c> parameter) and <paramref name="name"/> (their <c>DbName</c> parameter). Remove it before
    /// the database closes.
    /// </summary>
    public void AddDatabase(ushort id, string name, NativeDatabase database)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        fixed (byte* n = bytes)
        {
            NativeMethods.lp_query_engine_add_db(Handle, id, n, (nuint)bytes.Length, database.Pointer);
        }
    }

    /// <summary>
    /// Stops the functions from reading the database added under <paramref name="id"/>.
    /// </summary>
    public void RemoveDatabase(ushort id) => NativeMethods.lp_query_engine_remove_db(Handle, id);

    private static byte[] Check(int code, LpBuffer output)
    {
        var bytes = NativeDatabase.TakeBytes(output);
        if (code != 0) throw new NativeCallException(Encoding.UTF8.GetString(bytes));
        return bytes;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_engine is null) return;
        NativeMethods.lp_query_engine_free(_engine);
        _engine = null;
    }
}
