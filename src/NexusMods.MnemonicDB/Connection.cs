using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.HyperDuck;
using NexusMods.HyperDuck.Internals;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.DatomIterators;
using NexusMods.MnemonicDB.EventTypes;
using NexusMods.MnemonicDB.InternalTxFunctions;
using NexusMods.MnemonicDB.QueryFunctions;
using NexusMods.MnemonicDB.Storage;
using NexusMods.Native.Database;
using R3;
using Observable = System.Reactive.Linq.Observable;

namespace NexusMods.MnemonicDB;

using DatomChangeSet = ChangeSet<Datom, DatomKey, IDb>;

/// <summary>
///     Main connection class, co-ordinates writes and immutable reads
/// </summary>
public sealed class Connection : IConnection
{
    private readonly DatomStore _store;
    private readonly ILogger<Connection> _logger;

    private readonly DbStream _dbStream;
    private IDisposable? _dbStreamDisposable;
    private readonly IAnalyzer[] _analyzers;
    
    /// <summary>
    /// The ranges observers watch, matched against each transaction's changes by the Rust database. Used only on
    /// the event thread.
    /// </summary>
    private readonly NativeObservers _nativeObservers = new();
    private readonly Dictionary<ulong, IObserver<DatomChangeSet>> _observersById = new();
    private readonly Dictionary<IObserver<DatomChangeSet>, List<ulong>> _idsByObserver = new(ReferenceEqualityComparer.Instance);
    private ulong _nextObserverId;

    // Temporary storage for observers that are being processed
    private readonly Dictionary<IObserver<DatomChangeSet>, DatomChangeSet> _changeSets = new(ReferenceEqualityComparer.Instance);

    private readonly CancellationTokenSource _cts = new();
    private readonly BlockingCollection<IEvent> _pendingEvents = new(new ConcurrentQueue<IEvent>());
    private readonly ConcurrentBag<(Datom, Datom, IObserver<DatomChangeSet>)> _pendingObservers = [];
    private readonly string _prefix;
    private readonly ushort _queryUId = 0;
    private IDisposable? _reviser;
    
    private Thread _eventThread = null!;

    /// <summary>
    ///     Main connection class, co-ordinates writes and immutable reads
    /// </summary>
    public Connection(ILogger<Connection> logger, IDatomStore store, IServiceProvider provider, IEnumerable<IAnalyzer> analyzers, IQueryEngine? queryEngine = null, bool readOnlyMode = false, string? prefix = null)
    {
        ServiceProvider = provider;
        AttributeCache = store.AttributeCache;
        AttributeResolver = new AttributeResolver(provider, AttributeCache);
        _logger = logger;
        _store = (DatomStore)store;
        _dbStream = new DbStream();
        Revisions = new IsolatedObservable<IDb>(_dbStream, logger);
        _analyzers = analyzers.ToArray();
        _prefix = prefix ?? "default";
        ReadOnlyMode = readOnlyMode;
        Bootstrap(readOnlyMode);
        if (queryEngine is QueryEngine engine)
        {
            _queryEngine = engine;
            _queryUId = _queryEngine.RegisterConnection(this, _prefix);
            _reviser = Revisions
                .Subscribe(r =>
                {
                    var attrs = new HashSet<IAttribute>();
                    foreach (var d in r.RecentlyAdded)
                    {
                        if (AttributeResolver.TryGetAttribute(d.A, out var attr1))
                            attrs.Add(attr1);
                    }

                    _queryEngine?.Revise(attrs);
                });
        }
    }

    public bool ReadOnlyMode { get;}

    private void ProcessEvents()
    {
        List<IEvent> events = [];
        IEvent? startEvent = null;
        var startIndex = -1;
        var endIndex = -1;

        while (!_cts.IsCancellationRequested && !_pendingEvents.IsAddingCompleted)
        {
            events.Clear();

            try
            {
                var pendingEvent = _pendingEvents.Take(cancellationToken: _cts.Token);
                events.Add(pendingEvent);
            }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
            {
                break;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Exception trying to take a new event");
                break;
            }

            // NOTE(erri120): taking as many items as possible without blocking for batching
            while (!_cts.IsCancellationRequested && !_pendingEvents.IsAddingCompleted)
            {
                try
                {
                    if (_pendingEvents.TryTake(out var nextEvent)) events.Add(nextEvent);
                    else break;
                }
                catch (Exception)
                {
                    break;
                }
            }

            if (_cts.IsCancellationRequested || _pendingEvents.IsAddingCompleted) return;
            Debug.Assert(events.Count > 0);

            for (var i = 0; i < events.Count; i++)
            {
                var current = events[i];

                if (startEvent is not null)
                {
                    if (startEvent.GetType() == current.GetType())
                    {
                        endIndex = i;
                        continue;
                    }

                    ProcessEventsImpl();
                    startEvent = null;
                }

                if (startEvent is not null) continue;
                startEvent = current;
                startIndex = i;
                endIndex = i;
            }

            ProcessEventsImpl();
        }

        return;
        void ProcessEventsImpl()
        {
            Debug.Assert(startEvent is not null);
            Debug.Assert(startIndex != -1);
            Debug.Assert(endIndex != -1);
            var range = new Range(start: startIndex, end: endIndex + 1);
            Debug.Assert(range.GetOffsetAndLength(events.Count).Length > 0);
   
            try
            {
                switch (startEvent)
                {
                    case IObserveDatomsEvent:
                        ObserveAll(events, range);
                        break;
                    case UnSubscribeEvent:
                        UnsubscribeAll(events, range);
                        break;
                    case NewRevisionEvent:
                        ProcessNewRevisions(events, range);
                        break;
                    default:
                        throw new Exception($"Unknown event type: {startEvent.GetType()}");
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Exception processing {Count} events", endIndex - startIndex + 1);
            }

            startEvent = null;
            startIndex = -1;
            endIndex = -1;
        }
    }

    private void ProcessNewRevisions(List<IEvent> events, Range range)
    {
        for (var i = range.Start.Value; i < range.End.Value; i++)
        {
            var newRevisionEvent = events[i] as NewRevisionEvent;
            Debug.Assert(newRevisionEvent is not null);

            try
            {
                newRevisionEvent.Db.Analyze(newRevisionEvent.Prev, _analyzers);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to analyze db");
            }

            try
            {
                _dbStream.OnNext(newRevisionEvent.Db);
                ProcessObservers(newRevisionEvent.Db);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to notify the observers of transaction {TxId}", newRevisionEvent.Db.BasisTxId);
            }
            finally
            {
                // The transaction thread waits for this
                newRevisionEvent.OnFinished.Set();
            }
        }
    }

    private void ObserveAll(List<IEvent> events, Range range)
    {
        const int maxObserversBeforeParallel = 32;
        if (range.GetOffsetAndLength(events.Count).Length <= maxObserversBeforeParallel)
        {
            for (var i = range.Start.Value; i < range.End.Value; i++)
            {
                var observeDatomsEvent = events[i] as IObserveDatomsEvent;
                Debug.Assert(observeDatomsEvent is not null);

                if (TryPrime(observeDatomsEvent, out var primed))
                    AddObserver(primed.From, primed.To, primed.Observer);
            }
        }
        else
        {
            _pendingObservers.Clear();

            Parallel.For(fromInclusive: range.Start.Value, toExclusive: range.End.Value, i =>
            {
                var observeDatomsEvent = events[i] as IObserveDatomsEvent;
                Debug.Assert(observeDatomsEvent is not null);

                if (TryPrime(observeDatomsEvent, out var primed))
                    _pendingObservers.Add(primed);
            });

            foreach (var (from, to, observer) in _pendingObservers)
            {
                AddObserver(from, to, observer);
            }

            _pendingObservers.Clear();
        }
    }

    /// <summary>
    /// Sends an observer its first data. An observer whose data can't be loaded gets the error, and isn't added.
    /// </summary>
    private bool TryPrime(IObserveDatomsEvent observeDatomsEvent, out (Datom From, Datom To, IObserver<DatomChangeSet> Observer) primed)
    {
        try
        {
            primed = observeDatomsEvent.Prime(Db);
            return true;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to load the first data of an observer");
            observeDatomsEvent.Observer.OnError(e);
            primed = default;
            return false;
        }
    }

    private void AddObserver(Datom from, Datom to, IObserver<DatomChangeSet> observer)
    {
        var id = _nextObserverId++;
        _nativeObservers.Add(id, from.ToArray(), to.ToArray());
        _observersById[id] = observer;
        ref var ids = ref CollectionsMarshal.GetValueRefOrAddDefault(_idsByObserver, observer, out _);
        ids ??= [];
        ids.Add(id);
    }

    private void UnsubscribeAll(List<IEvent> events, Range range)
    {
        for (var i = range.Start.Value; i < range.End.Value; i++)
        {
            var unSubscribeEvent = events[i] as UnSubscribeEvent;
            Debug.Assert(unSubscribeEvent is not null);

            if (!_idsByObserver.Remove(unSubscribeEvent.Observer, out var ids)) continue;
            foreach (var id in ids)
            {
                _nativeObservers.Remove(id);
                _observersById.Remove(id);
            }
        }
    }

    /// <summary>
    /// Scrubs the transaction stream so that we only ever move forward and never repeat transactions
    /// </summary>
    private IDisposable ProcessUpdates(IObservable<IDb> dbStream)
    {
        IDb? prev = null;

        return dbStream.Subscribe(idb =>
        {
            if (_isDisposed) return;

            var db = idb;
            db.Connection = this;

            using var manualResetEventSlim = new ManualResetEventSlim();

            try
            {
                _pendingEvents.Add(new NewRevisionEvent(prev, db, manualResetEventSlim), _cts.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
            {
                return;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Exception adding event to queue");
                return;
            }

            try
            {
                manualResetEventSlim.Wait(cancellationToken: _cts.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
            {
                return;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Exception waiting on semaphore");
                return;
            }
        });
    }

    private void ProcessObservers(IDb db)
    {
        if (_observersById.Count == 0) return;

        // The Rust database pairs the transaction's datoms into changes and finds the observers they reach.
        var snapshot = (Snapshot)db.Snapshot;
        var result = _store.Database.Changes(_nativeObservers, snapshot.Native, db.BasisTxId.Value);
        if (result.Observers.Length == 0) return;

        var recentlyAdded = db.RecentlyAdded;
        var cache = db.AttributeCache;
        var changes = new Change<Datom, DatomKey>[result.Changes.Length];
        for (var i = 0; i < changes.Length; i++)
        {
            var change = result.Changes[i];
            var datom = recentlyAdded[change.Datom];
            changes[i] = change.Kind switch
            {
                NativeChangeKind.Update => new Change<Datom, DatomKey>(ChangeReason.Update, CreateKey(datom, datom.A), datom, recentlyAdded[change.Previous]),
                NativeChangeKind.Remove => new Change<Datom, DatomKey>(ChangeReason.Remove, CreateKey(datom, datom.A, cache.IsCardinalityMany(datom.A)), datom),
                _ => new Change<Datom, DatomKey>(ChangeReason.Add, CreateKey(datom, datom.A, cache.IsCardinalityMany(datom.A)), datom),
            };
        }

        _changeSets.Clear();
        foreach (var (id, hits) in result.Observers)
        {
            if (!_observersById.TryGetValue(id, out var observer)) continue;
            ref var changeSet = ref CollectionsMarshal.GetValueRefOrAddDefault(_changeSets, observer, out _);
            changeSet ??= new DatomChangeSet(db);
            foreach (var hit in hits)
                changeSet.Add(changes[hit]);
        }

        // Release all the sends
        foreach (var (subject, changeSet) in _changeSets)
        {
            subject.OnNext(changeSet);
        }
        _changeSets.Clear();
    }
    
    /// <inheritdoc />
    public IServiceProvider ServiceProvider { get; set; }

    /// <inheritdoc />
    public IDatomStore DatomStore => _store;
    
    /// <inheritdoc />
    public IDb Db
    {
        get
        {
            var val = _dbStream;
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (val == null)
                ThrowNullDb();
            return _dbStream.Current;
        }
    }

    /// <inheritdoc />
    public AttributeResolver AttributeResolver { get; }

    /// <inheritdoc />
    public AttributeCache AttributeCache { get; }

    private static void ThrowNullDb()
    {
        throw new InvalidOperationException("Connection not started, did you forget to start the hosted service?");
    }


    /// <inheritdoc />
    public TxId TxId => _store.AsOfTxId;

    /// <inheritdoc />
    public IDb AsOf(TxId txId)
    {
        var db = Db;
        if (db.BasisTxId == txId) 
            return db;
        
        return ViewSnapshot.AsOf((Snapshot)_store.GetSnapshot(), txId, AttributeCache).MakeDb(txId, AttributeCache, this);
    }

    /// <inheritdoc />
    public IDb History()
    {
        return ViewSnapshot.History((Snapshot)_store.GetSnapshot(), AttributeCache).MakeDb(TxId, AttributeCache, this);
    }

    /// <inheritdoc />
    public IMainTransaction BeginTransaction()
    {
        return new Transaction(connection: this);
    }

    /// <inheritdoc />
    public IAnalyzer[] Analyzers => _analyzers;


    /// <inheritdoc />
    public async Task<ICommitResult> Excise(EntityId[] entityIds)
    {
        var tx = new Transaction(this);
        tx.Set(new Excise(entityIds));
        return await tx.Commit();
    }


    /// <inheritdoc />
    public async Task<ICommitResult> ScanUpdate(IConnection.ScanFunction function)
    {
        var tx = new Transaction(this);
        tx.Set(new ScanUpdate(function));
        return await tx.Commit();
    }
    
    public Task FlushQueries()
    {
        return _queryEngine!.DuckDb.FlushQueries();
    }

    /// <inheritdoc />
    public async Task<ICommitResult> FlushAndCompact(bool verify = false)
    {
        var tx = new Transaction(this);
        tx.Set(new FlushAndCompact(verify));
        return await tx.Commit();
    }

    /// <inheritdoc />
    public Task UpdateSchema(params IAttribute[] attribute)
    {
        return Transact(new SimpleMigration(attribute));
    }

    /// <inheritdoc />
    public SchemaMigrationPlan PlanMigrations(ushort[] known)
    {
        var plan = _store.MigrationPlan(known);
        return new SchemaMigrationPlan(plan.Current, plan.Pending, plan.Newer);
    }

    /// <inheritdoc />
    public async Task<ICommitResult> SetUpSchema(ushort[] known)
    {
        var tx = new Transaction(this);
        tx.Set(new SchemaSetup(known));
        return await tx.Commit();
    }

    /// <inheritdoc />
    public Task<ICommitResult> CommitMigration(IMainTransaction tx, ushort migrationId)
    {
        return ((Transaction)tx).CommitMigration(migrationId);
    }

    public IObservable<DatomChangeSet> ObserveDatoms<TDescriptor>(TDescriptor descriptor) 
        where TDescriptor : ISliceDescriptor
    {
        var observable = Observable.Create<DatomChangeSet>(observer =>
        {
            if (_isDisposed) return Disposable.Empty;

            try
            {
                _pendingEvents.Add(new ObserveDatomsEvent<TDescriptor>(descriptor, observer), _cts.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
            {
                return Disposable.Empty;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Exception adding event to queue");
                return Disposable.Empty;
            }

            return Disposable.Create((observer, this), static state =>
            {
                var (sObserver, self) = state;
                
                try
                {
                    self._pendingEvents.Add(new UnSubscribeEvent(sObserver), self._cts.Token);
                }
                catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
                {
                    return;
                }
                catch (Exception e)
                {
                    self._logger.LogError(e, "Exception adding event to queue");
                    return;
                }
            });
        });

        return new IsolatedObservable<DatomChangeSet>(observable, _logger);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static DatomKey CreateKey(Datom datom, AttributeId attrId, bool isMany = false)
    {
        return new DatomKey(datom.E, attrId, isMany ? datom.ValueMemory : Memory<byte>.Empty);
    }

    /// <inheritdoc />
    public IObservable<IDb> Revisions { get; }
    
    internal async Task<ICommitResult> Transact(IInternalTxFunction fn)
    {
        StoreResult newTx;
        IDb newDb;

        (newTx, newDb) = await _store.TransactAsync(fn);
        newDb.Connection = this;
        var result = new CommitResult(newDb, newTx.Remaps);
        return result;
    }

    private void Bootstrap(bool readOnlyMode)
    {
        try
        {
            var initialSnapshot = _store.GetSnapshot();
            var initialDb = initialSnapshot.MakeDb(TxId, AttributeCache, this);
            initialDb.Connection = this;
            AttributeCache.Reset(initialDb);
            initialDb.Analyze(null, _analyzers);
            
            var declaredAttributes = AttributeResolver.DefinedAttributes.OrderBy(a => a.Id.Id).ToArray();
            _dbStream.OnNext(initialDb);
            
            _eventThread = new Thread(ProcessEvents)
            {
                Name = "MnemonicDB: Event Thread",
                IsBackground = true
            };
            _eventThread.Start();
            
            if (!readOnlyMode)
                _store.Transact(new SimpleMigration(declaredAttributes));
            
            _dbStreamDisposable = ProcessUpdates(_store.TxLog);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to prepare the database");
            Dispose();
            throw;
        }
    }
    
    private bool _isDisposed;
    private readonly QueryEngine? _queryEngine;
    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed) return;

        _reviser?.Dispose();
        _queryEngine?.RemoveConnection(_queryUId);
        
        _cts.Cancel();

        _dbStreamDisposable?.Dispose();
        _pendingEvents.CompleteAdding();
        // The event thread reads the observers: free them only once it has stopped.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (_eventThread is not null && _eventThread != Thread.CurrentThread && _eventThread.Join(TimeSpan.FromSeconds(10)))
            _nativeObservers.Dispose();
        _pendingEvents.Dispose();

        _isDisposed = true;
    }

    public HyperDuck.DuckDB DuckDBQueryEngine => _queryEngine!.DuckDb;
}
