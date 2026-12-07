using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.HyperDuck;
using NexusMods.HyperDuck.Adaptor;
using NexusMods.HyperDuck.Adaptor.Impls;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.MnemonicDB.QueryFunctions;
using NexusMods.Native.Database;
using NexusMods.MnemonicDB.Storage;

namespace NexusMods.MnemonicDB;

/// <summary>
/// Container class for the DuckDB based query engine elements
/// </summary>
public class QueryEngine : IQueryEngine, IAsyncDisposable
{
    public record ActiveConnection(ushort LocalId, string Name, ushort UniqueId, IConnection Connection);
    
    private readonly Registry _registry;
    private readonly HyperDuck.DuckDB _db;
    private readonly IAttribute[] _declaredAttributes;
    private readonly Dictionary<string, IAttribute> _attrsByShortName;
    private LogicalType _attrEnumLogicalType;
    private LogicalType _valueTagEnum;
    private ConcurrentDictionary<ushort, ActiveConnection> _connections = new();
    private readonly ModelDefinition[] _models;
    private readonly NativeQueryEngine _native;
    private readonly TableRevision _datomsRevision;
    private readonly (ModelDefinition Model, TableRevision Revision)[] _modelRevisions;
    
    public record AttrEnumEntry(IAttribute Attribute, ushort EnumId, string ShortName);

    public readonly AttrEnumEntry[] AttrEnumEntries;

    public QueryEngine(IServiceProvider services)
    {
        _registry = new Registry(services.GetServices<IResultAdaptorFactory>(),
            services.GetServices<IRowAdaptorFactory>(), 
            services.GetServices<IValueAdaptorFactory>(),
            services.GetServices<IBindingConverter>(),
            services.GetServices<AmbientSqlFragment>());
        _db = HyperDuck.DuckDB.Open(_registry, services.GetServices<ATableFunction>(), services.GetServices<AScalarFunction>());
        _declaredAttributes = services.GetServices<IAttribute>().OrderBy(a => a.Id.Id).ToArray();
        _attrsByShortName = _declaredAttributes.ToDictionary(a => a.ShortName, a => a);
        _attrEnumLogicalType = LogicalType.CreateEnum(_declaredAttributes.Select(s => s.ShortName).Prepend("UNKNOWN").ToArray());
        
        var entries = new List<AttrEnumEntry>();
        entries.Add(new AttrEnumEntry(null!, 0, "UNKNOWN"));
        var idx = 1;
        foreach (var entry in _declaredAttributes)
        {
            entries.Add(new AttrEnumEntry(entry, (ushort)idx, entry.ShortName));
            idx += 1;
        }

        AttrEnumEntries = entries.ToArray();
        
        _models = services.GetServices<ModelDefinition>().ToArray();

        // mdb_Datoms and the model functions are in Rust (native/lilypad_core/src/query.rs); live queries learn
        // of their changes through these revisions.
        _native = NativeQueryEngine.Create(HyperDuck.DuckDB.GetNativeExport, NativeConfig("mdb"));
        _db.WithNativeConnection(_native.Register);
        _datomsRevision = new TableRevision { Name = "MDB_DATOMS" };
        _db.RegisterRevision(_datomsRevision);
        _modelRevisions = _models.Select(m => (m, new TableRevision { Name = $"MDB_{m.Name}".ToUpperInvariant() })).ToArray();
        foreach (var (_, revision) in _modelRevisions)
            _db.RegisterRevision(revision);

        DuckDb.Register(new ActiveConnectionsTable(this));
    }

    /// <summary>
    /// What the Rust table functions offer: the declared attributes in id order, then any others the models use,
    /// the models, and the value tag names.
    /// </summary>
    private byte[] NativeConfig(string prefix)
    {
        var attributes = new List<IAttribute>(_declaredAttributes);
        var indexes = new Dictionary<Symbol, int>();
        for (var i = 0; i < attributes.Count; i++)
            indexes[attributes[i].Id] = i;
        int IndexOf(IAttribute attribute)
        {
            if (indexes.TryGetValue(attribute.Id, out var i)) return i;
            attributes.Add(attribute);
            return indexes[attribute.Id] = attributes.Count - 1;
        }

        var models = _models.Select(m => new
        {
            name = m.Name,
            primary = IndexOf(m.PrimaryAttribute),
            attributes = m.AllAttributes.Select(IndexOf).ToArray(),
        }).ToArray();

        var config = new
        {
            prefix,
            attributes = attributes.Select((a, i) => new
            {
                symbol = a.Id.Id,
                shortName = a.ShortName,
                column = a.Id.Name,
                tag = (byte)a.LowLevelType,
                many = a.Cardinalty == Cardinality.Many,
                kind = a.ValueType == typeof(bool) && a.LowLevelType == ValueTag.UInt8 ? "bool"
                    : a.ValueType == typeof(DateTimeOffset) && a.LowLevelType == ValueTag.Int64 ? "dateTime"
                    : "plain",
                declared = i < _declaredAttributes.Length,
            }),
            models,
            valueTags = Enumerable.Range(0, (int)Enum.GetValues<ValueTag>().Max() + 1)
                .Select(i => Enum.GetName(typeof(ValueTag), i) ?? $"UnknownValueTag{i}"),
        };
        return JsonSerializer.SerializeToUtf8Bytes(config);
    }

    /// <summary>
    /// Marks the table functions that read any of <paramref name="attributes"/> as changed, so live queries over
    /// them run again.
    /// </summary>
    internal void Revise(IReadOnlySet<IAttribute> attributes)
    {
        _datomsRevision.Revise();
        foreach (var (model, revision) in _modelRevisions)
        {
            if (attributes.Overlaps(model.AllAttributes))
                revision.Revise();
        }
    }
    public Dictionary<string, IAttribute> AttributesByShortName => _attrsByShortName;
    
    public ActiveConnection[] Connections => _connections.Values.ToArray();

    internal ushort RegisterConnection(Connection connection, string name)
    {
        var uid = DuckDb.RegisterGlobalObject(connection);
        _connections[uid] = new ActiveConnection(uid, name, uid, connection);
        _native.AddDatabase(uid, name, ((DatomStore)connection.DatomStore).Database);
        return uid;
    }

    internal void RemoveConnection(ushort uid)
    {
        _native.RemoveDatabase(uid);
        if (_connections.Remove(uid, out _)) 
            DuckDb.DisposeGlobalObject(uid);
    }

    internal IConnection? GetConnectionByName(string name = "default")
    {
        foreach (var (_, item) in _connections)
            if (string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
                return item.Connection;
        return null;
    }

    internal IConnection? GetConnectionByUid(ushort uid)
    {
        return _connections.TryGetValue(uid, out var item) ? item.Connection : null;
    }



    public LogicalType AttrEnum => _attrEnumLogicalType;

    public int AttrEnumWidth => _attrsByShortName.Count > 255 ? 2 : 1;


    public async ValueTask DisposeAsync()
    {
        _attrEnumLogicalType.Dispose();
        await _db.DisposeAsync().ConfigureAwait(false);
        // The registered functions keep the engine alive inside DuckDB until it closes (above).
        _native.Dispose();
    }

    public HyperDuck.DuckDB DuckDb => _db;
}
