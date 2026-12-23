using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.DatomIterators;
using NexusMods.MnemonicDB.Abstractions.Internals;
using NexusMods.MnemonicDB.Abstractions.IndexSegments;
using NexusMods.MnemonicDB.InternalTxFunctions;
using NexusMods.Native.Database;

namespace NexusMods.MnemonicDB.Storage;

/// <summary>
/// The datom store: a queue of transactions in front of the Rust database (<c>native/lilypad_db</c>), which stores
/// the datoms, processes each transaction (temporary ids, retractions, history, unique values) and serves reads.
/// </summary>
public sealed partial class DatomStore : IDatomStore
{
    internal readonly ILogger<DatomStore> Logger;
    private readonly AttributeCache _attributeCache;
    public readonly DatomStoreSettings Settings;

    private readonly NativeDatabase _database;
    private readonly BlockingCollection<IInternalTxFunctionImpl> _pendingTransactions;
    private readonly DbStream _dbStream;
    private TxId _asOfTx = TxId.MinValue;

    private IDb? _currentDb;

    private static readonly TimeSpan TransactionTimeout = TimeSpan.FromMinutes(120);

    /// <summary>
    /// Temporary ids of the transaction being logged and the ids they became.
    /// </summary>
    private FrozenDictionary<EntityId, EntityId> _remaps = FrozenDictionary<EntityId, EntityId>.Empty;

    /// <summary>
    /// The thread consuming and logging transactions
    /// </summary>
    private Thread? _loggerThread;

    private readonly CancellationTokenSource _shutdownToken = new();
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// The current read view of the database.
    /// </summary>
    internal Snapshot CurrentSnapshot { get; private set; } = null!;

    /// <summary>
    /// The Rust database.
    /// </summary>
    internal NativeDatabase Database => _database;

    /// <summary>
    /// DI constructor
    /// </summary>
    public DatomStore(
        ILogger<DatomStore> logger,
        DatomStoreSettings settings,
        TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _dbStream = new DbStream();
        _attributeCache = new AttributeCache();
        _pendingTransactions = new BlockingCollection<IInternalTxFunctionImpl>(new ConcurrentQueue<IInternalTxFunctionImpl>());

        Logger = logger;
        Settings = settings;

        var path = settings.Path?.ToString();
        if (settings.Path is { } folder)
            folder.Parent.CreateDirectory();
        _database = NativeDatabase.Open(path, durable: !settings.IsInMemory, clock: () => _timeProvider.GetUtcNow().UtcTicks);

        Bootstrap();
    }

    /// <inheritdoc />
    public TxId AsOfTxId => _asOfTx;

    /// <inheritdoc />
    public AttributeCache AttributeCache => _attributeCache;

    /// <inheritdoc />
    public async Task<(StoreResult, IDb)> TransactAsync(IInternalTxFunction fn)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        var casted = (IInternalTxFunctionImpl)fn;
        _pendingTransactions.Add(casted);

        var task = casted.Task;
        if (await Task.WhenAny(task, Task.Delay(TransactionTimeout)) == task)
        {
            return await task;
        }
        Logger.LogError("Transaction didn't complete after {Timeout}", TransactionTimeout);
        throw new TimeoutException($"Transaction didn't complete after {TransactionTimeout}");
    }

    /// <inheritdoc />
    public (StoreResult, IDb) Transact(IInternalTxFunction fn)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        var casted = (IInternalTxFunctionImpl)fn;
        _pendingTransactions.Add(casted);

        var task = casted.Task;
        if (Task.WhenAny(task, Task.Delay(TransactionTimeout)).Result == task)
        {
            return task.Result;
        }

        Logger.LogError("Transaction didn't complete after {Timeout}", TransactionTimeout);
        throw new TimeoutException($"Transaction didn't complete after {TransactionTimeout}");
    }

    /// <inheritdoc />
    public IObservable<IDb> TxLog => _dbStream;

    /// <inheritdoc />
    public (StoreResult, IDb) Transact(IndexSegment segment)
    {
        return Transact(new IndexSegmentTransaction(segment));
    }

    /// <inheritdoc />
    public Task<(StoreResult, IDb)> TransactAsync(IndexSegment segment)
    {
        return TransactAsync(new IndexSegmentTransaction(segment));
    }

    /// <inheritdoc />
    public ISnapshot GetSnapshot()
    {
        return CurrentSnapshot;
    }

    private bool _isDisposed;

    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _pendingTransactions.CompleteAdding();
        _shutdownToken.Cancel();
        // The logger thread may be inside a native call: let it finish before the database closes.
        if (_loggerThread is not null && _loggerThread != Thread.CurrentThread)
            _loggerThread.Join(TimeSpan.FromMinutes(1));
        _dbStream.Dispose();

        // Give back the space of freed pages while nothing else uses the file (the owner's choice, 2026-12-07).
        var sw = Stopwatch.StartNew();
        var notCompacted = _database.Close(compact: !Settings.IsInMemory);
        if (notCompacted is not null)
            Logger.LogWarning("The database closed without compacting: {Reason}", notCompacted);
        else if (!Settings.IsInMemory)
            Logger.LogInformation("Compacted and closed the database in {Elapsed}ms", sw.ElapsedMilliseconds);
    }

    private void ConsumeTransactions()
    {
        try
        {
            while (!_pendingTransactions.IsCompleted && !_shutdownToken.Token.IsCancellationRequested)
            {
                if (!_pendingTransactions.TryTake(out var txFn, millisecondsTimeout: -1, cancellationToken: _shutdownToken.Token))
                    continue;
                try
                {
                    var result = Log(txFn);

                    var sw = Stopwatch.StartNew();
                    FinishTransaction(result, txFn);

                    var elapsed = sw.Elapsed;
                    if (elapsed >= HighPerformanceLogging.LoggingThreshold) HighPerformanceLogging.TransactionPostProcessedLong(Logger, result.AssignedTxId, elapsed);
                    else HighPerformanceLogging.TransactionPostProcessed(Logger, result.AssignedTxId, elapsed.TotalMilliseconds);
                }
                catch (Exception ex)
                {
                    txFn.SetException(ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // ignored
        }
        catch (Exception ex)
        {
            try
            {
                Logger.LogError(ex, "Transaction consumer crashed");
            }
            catch (Exception)
            {
                // Do nothing, if the logger itself is not usable
            }
        }
    }

    /// <summary>
    /// Given the new store result, process the new database state, complete the transaction and notify the observers
    /// </summary>
    private void FinishTransaction(StoreResult result, IInternalTxFunctionImpl pendingTransaction)
    {
        // The next transaction may replace the field before the task runs
        var db = _currentDb!.WithNext(result, result.AssignedTxId);
        _currentDb = db;
        _dbStream.OnNext(db);
        Task.Run(() => pendingTransaction.Complete(result, db));
    }

    /// <summary>
    /// Reads the state of the database. The Rust database writes the built-in attributes itself when it is new.
    /// </summary>
    private void Bootstrap()
    {
        try
        {
            CurrentSnapshot = new Snapshot(_database.Snapshot(), _attributeCache);
            _asOfTx = TxId.From(CurrentSnapshot.TxId);
            Logger.LogInformation("Opened the datom store, last tx: {LastTx}", _asOfTx.Value.ToString("x"));
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to bootstrap the datom store");
            throw;
        }

        _currentDb = CurrentSnapshot.MakeDb(_asOfTx, _attributeCache);
        _attributeCache.Reset(_currentDb);
        _dbStream.OnNext(_currentDb);
        _loggerThread = new Thread(ConsumeTransactions)
        {
            IsBackground = true,
            Name = "MnemonicDB Transaction Logger",
        };
        _loggerThread.Start();
    }

    private StoreResult Log(IInternalTxFunctionImpl pendingTransaction)
    {
        _remaps = FrozenDictionary<EntityId, EntityId>.Empty;

        pendingTransaction.Execute(this);

        return new StoreResult
        {
            AssignedTxId = _asOfTx,
            Remaps = _remaps,
            Snapshot = CurrentSnapshot,
        };
    }

    /// <summary>
    /// Takes a new snapshot after a write, and records the transaction's id and new ids.
    /// </summary>
    private void Committed(NativeTxResult? result)
    {
        if (result is { } tx)
        {
            _asOfTx = TxId.From(tx.TxId);
            _remaps = tx.Remaps.ToFrozenDictionary(r => EntityId.From(r.TempId), r => EntityId.From(r.NewId));
        }

        CurrentSnapshot = new Snapshot(_database.Snapshot(), _attributeCache);
    }

    /// <summary>
    /// Logs a transaction of datoms (with temporary ids) as one new transaction.
    /// </summary>
    internal void LogDatoms(IndexSegment segment)
    {
        LogSegment(segment, () => _database.Transact(segment.Data.Span, segment.Count));
    }

    /// <summary>
    /// Logs the changes of a migration with its log item and the new schema version, as one new transaction.
    /// </summary>
    internal void LogMigration(IndexSegment segment, ushort migrationId)
    {
        LogSegment(segment, () => _database.TransactMigration(segment.Data.Span, segment.Count, migrationId));
    }

    private void LogSegment(IndexSegment segment, Func<NativeTxResult> transact)
    {
        NativeTxResult result;
        try
        {
            result = transact();
        }
        catch (NativeUniqueConstraintException e)
        {
            var attribute = AttributeId.From(e.Attribute);
            var prefix = new KeyPrefix(EntityId.From(0), attribute, TxId.MinValue, false, _attributeCache.GetValueTag(attribute));
            throw new UniqueConstraintException(new Datom(prefix, e.Value));
        }

        Committed(result);
        if (TouchesAttributes(segment, result))
            _attributeCache.Reset(CurrentSnapshot.MakeDb(_asOfTx, _attributeCache));
    }

    /// <summary>
    /// Sets up the schema version of a new database (see <see cref="NativeDatabase.InitialSchema"/>).
    /// </summary>
    internal void SetUpSchema(ushort[] known)
    {
        Committed(_database.InitialSchema(known));
    }

    /// <summary>
    /// The schema version and the migrations still due.
    /// </summary>
    internal NativeMigrationPlan MigrationPlan(ushort[] known) => _database.MigrationPlan(known);

    private static bool TouchesAttributes(IndexSegment segment, NativeTxResult result)
    {
        foreach (var (_, newId) in result.Remaps)
        {
            if (EntityId.From(newId).Partition == PartitionId.Attribute) return true;
        }

        foreach (var datom in segment)
        {
            if (datom.E.Partition == PartitionId.Attribute) return true;
        }

        return false;
    }

    /// <summary>
    /// Removes entities and every trace of them, as one new transaction.
    /// </summary>
    internal void Excise(EntityId[] ids)
    {
        var raw = ids.Select(id => id.Value).ToArray();
        Committed(_database.Excise(raw));
    }

    /// <summary>
    /// Brings the stored attribute definitions in line with the declared ones; a new transaction if anything
    /// changed.
    /// </summary>
    internal void Migrate(IAttribute[] attributes)
    {
        var definitions = new List<byte>();
        foreach (var attribute in attributes)
        {
            var symbol = System.Text.Encoding.UTF8.GetBytes(attribute.Id.Id);
            definitions.AddRange(BitConverter.GetBytes(checked((ushort)symbol.Length)));
            definitions.AddRange(symbol);
            definitions.Add((byte)attribute.LowLevelType);
            definitions.Add((byte)attribute.IndexedFlags);
            definitions.Add(attribute.Cardinalty == Cardinality.Many ? (byte)1 : (byte)0);
            definitions.Add(attribute.NoHistory ? (byte)1 : (byte)0);
            definitions.Add(attribute.DeclaredOptional ? (byte)1 : (byte)0);
        }

        var result = _database.Migrate(definitions.ToArray());
        if (result is null) return;

        Committed(result);
        _attributeCache.Reset(CurrentSnapshot.MakeDb(_asOfTx, _attributeCache));
    }

    /// <summary>
    /// Rewrites stored datoms in place, without a new transaction.
    /// </summary>
    internal void ScanUpdate(NativeScanFunction function)
    {
        if (!_database.ScanUpdate(function)) return;
        Committed(null);
        _attributeCache.Reset(CurrentSnapshot.MakeDb(_asOfTx, _attributeCache));
    }
}
