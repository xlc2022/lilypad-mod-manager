using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.HyperDuck.Adaptor;
using NexusMods.HyperDuck.Adaptor.Impls;
using NexusMods.HyperDuck.Exceptions;
using NexusMods.HyperDuck.Internals;

namespace NexusMods.HyperDuck;

public class DuckDB : IAsyncDisposable, IQueryMixin
{

    private Database _db;
    private readonly IRegistry _registry;
    private readonly ConcurrentBag<PooledConnection> _connections = [];
    private readonly ConcurrentBag<PooledConnection> _allConnections = [];
    private uint _nextGlobalId = 0;
    private readonly ConcurrentDictionary<object, ushort> _globalIds = new();
    private readonly ConcurrentDictionary<ushort, object> _globalObjects = new();
    
    internal readonly ILogger Logger;
    internal readonly Lazy<LiveQueryUpdater> LiveQueryUpdater;
    internal readonly ConcurrentDictionary<string, TableRevision> TableFunctions = new();
    private readonly TimeSpan _delay;
    private bool _disposed;
    private readonly JsonSerializerOptions _referencedFunctionsJsonOptions;

    private static byte[] ReferencedFunctionsPrefix = "EXPLAIN (FORMAT JSON) "u8.ToArray();

    private DuckDB(IRegistry registry, IEnumerable<ATableFunction> tableFunctions, IEnumerable<AScalarFunction> scalarFunctions, ILogger logger)
    {
        _disposed = false;
        Logger = logger;
        LiveQueryUpdater = new Lazy<LiveQueryUpdater>(() => new LiveQueryUpdater(logger));
        _registry = registry;
        _db = Database.OpenInMemory();
        
        // Query plans get get pretty deep, and the default of 64 levels is not enough 
        _referencedFunctionsJsonOptions = new JsonSerializerOptions(JsonSerializerOptions.Default)
        {
            MaxDepth = 1024
        };

        using var conn = Connect();
        foreach (var fragment in _registry.Fragments)
        {
            using var _ = conn.Query(fragment.SQL);
        }
        
        foreach (var tableFunction in tableFunctions)
        {
            Register(tableFunction);
        }
        
        foreach (var scalarFunction in scalarFunctions)
        {
            Register(scalarFunction);
        }
    }

    public static DuckDB Open()
    {
        return new DuckDB(new Registry([], [], [], [], []), [], [], NullLogger.Instance);
    }

    public static DuckDB Open(IRegistry registry)
    {
        return new DuckDB(registry, [], [], NullLogger.Instance);
    }
    
    public static DuckDB Open(IRegistry registry, IEnumerable<ATableFunction> tableFunctions, IEnumerable<AScalarFunction> scalarFunctions, ILogger logger)
    {
        return new DuckDB(registry, tableFunctions, scalarFunctions, logger);
    }

    public IRegistry Registry => _registry;



    [MustDisposeResource]
    public PooledConnection Connect()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_connections.TryTake(out var pooledConnection))
            return pooledConnection;
        
        var connection = _db.Connect(this);
        pooledConnection = new PooledConnection(connection, this);
        _allConnections.Add(pooledConnection);
        return pooledConnection;
    }




    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        
        // The updater may be in the middle of a query: stop it while the connections still work
        if (LiveQueryUpdater.IsValueCreated)
            await LiveQueryUpdater.Value.DisposeAsync().ConfigureAwait(false);
        _disposed = true;
        
        while (_allConnections.TryTake(out var connection))
        {
            connection.Destroy();
        }

        _db.Dispose();
    }

    public DuckDB DuckDBQueryEngine => this;

    public Task FlushQueries()
    {
        return LiveQueryUpdater.Value.FlushAsync();
    }

    internal void Return(PooledConnection pooledConnection)
    {
        _connections.Add(pooledConnection);
    }

    public void Register(ATableFunction aTableFunction)
    {
        using var conn = Connect();
        aTableFunction.Register(conn.Connection);
        TableFunctions[aTableFunction.Name.ToUpper()] = aTableFunction;
    }
    
    /// <summary>
    /// Makes live queries that read a table function registered by native code (see
    /// <see cref="WithNativeConnection"/>) run again when <paramref name="revision"/> changes.
    /// </summary>
    public void RegisterRevision(TableRevision revision)
    {
        TableFunctions[revision.Name.ToUpperInvariant()] = revision;
    }

    /// <summary>
    /// Calls <paramref name="action"/> with a raw <c>duckdb_connection</c> of this database, for native code that
    /// registers its own functions. The connection must not be kept.
    /// </summary>
    public void WithNativeConnection(Action<nint> action)
    {
        using var conn = Connect();
        action(conn.Connection.NativeHandle);
    }

    /// <summary>
    /// The address of a function of the DuckDB C API, from the DuckDB library this one uses.
    /// </summary>
    public static nint GetNativeExport(string name)
    {
        var library = NativeLibrary.Load(GlobalConstants.LibraryName, typeof(DuckDB).Assembly, null);
        return NativeLibrary.GetExport(library, name);
    }

    public void Register(AScalarFunction aTableFunction)
    {
        using var conn = Connect();
        aTableFunction.Register(conn.Connection);
    }
    
    /// <summary>
    /// Gets the JSON query plan for a specific query
    /// </summary>
    public HashSet<TableRevision> GetReferencedFunctions(IQuery query)
    {

        var fullSql = ReferencedFunctionsPrefix.Length + query.Sql.Sql.Length;
        var fullbytes = new byte[fullSql];
        Array.Copy(ReferencedFunctionsPrefix, fullbytes, ReferencedFunctionsPrefix.Length);
        query.Sql.Sql.CopyTo(fullbytes, ReferencedFunctionsPrefix.Length);

        var result = ((IQueryMixin)this).Query<(string, string)>(new HashedQuery(fullbytes), query.Parameters);

        var plan
            = JsonSerializer.Deserialize<QueryPlanNode[]>(result.First().Item2, _referencedFunctionsJsonOptions)!;
        
        HashSet<TableRevision> touchedFunctions = [];
        foreach (var node in plan)
        {
            AnalyzeNode(node, touchedFunctions);
        }
        
        return touchedFunctions;
    }
    
    private void AnalyzeNode(QueryPlanNode node, HashSet<TableRevision> touchedFunctions)
    {
        if (node.ExtraInfo?.Function is { } functionName)
        {
            if (TableFunctions.TryGetValue(functionName, out var function))
                touchedFunctions.Add(function);
        }
        foreach (var child in node.Children)
            AnalyzeNode(child, touchedFunctions);
    }

    public ushort RegisterGlobalObject(object obj)
    {
        var globalId = (ushort)Interlocked.Increment(ref _nextGlobalId);
        _globalIds[obj] = globalId;
        _globalObjects[globalId] = obj;
        return globalId;
    }

    public void DisposeGlobalObject(ushort id)
    {
        if (_globalIds.TryGetValue(id, out var obj))
            _globalObjects.TryRemove(obj, out _);
    }

    public ushort IdFor(object conn)
    {
        return _globalIds[conn];
    }

    public object ObjectFor(ushort id)
    {
        return _globalObjects[id];
    }

    public void ExecuteNoPepare(string sql)
    {
        using var conn = Connect();
        using var _ = conn.Query(sql);
    }
}
