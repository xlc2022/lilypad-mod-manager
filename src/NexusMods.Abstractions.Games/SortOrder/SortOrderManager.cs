using System.Collections.Frozen;
using DynamicData;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Loadouts;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.NexusModsApi;
using R3;
using OneOf;

namespace NexusMods.Abstractions.Games;

/// <summary>
/// Implementation for ISortOrderManager
/// Responsible for subscribing and updating sortOrders for all registered varieties when loadouts or collections change.
/// </summary>
public class SortOrderManager : ISortOrderManager, IDisposable, IAsyncDisposable
{
    private readonly IServiceProvider _serviceProvider; 
    private readonly IConnection _connection;
    private IDisposable? _subscription;
    private readonly ILogger<SortOrderManager> _logger;
    
    private FrozenDictionary<SortOrderVarietyId, ISortOrderVariety> _sortOrderVarieties;

    // Change handlers run on background threads and query the database. Dispose has to wait for the
    // ones already running: the host disposes the database right after this manager, and a handler
    // that is still querying a closed database crashes the whole process (seen as 0xC0000005 in
    // DuckDB on Windows CI).
    private static readonly TimeSpan DisposeWaitTimeout = TimeSpan.FromSeconds(30);
    private readonly Lock _handlerLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _runningHandlers;
    private TaskCompletionSource? _handlersFinished;
    private bool _disposed;

    public SortOrderManager(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _connection = _serviceProvider.GetRequiredService<IConnection>();
        _sortOrderVarieties = FrozenDictionary<SortOrderVarietyId, ISortOrderVariety>.Empty;
        _logger = _serviceProvider.GetRequiredService<ILogger<SortOrderManager>>();
    }

    /// <inheritdoc />
    public async ValueTask UpdateLoadOrders(LoadoutId loadoutId, Optional<CollectionGroupId> collectionGroupId = default, CancellationToken token = default)
    {
        var parentEntity = collectionGroupId.HasValue
            ? OneOf<LoadoutId, CollectionGroupId>.FromT1(collectionGroupId.Value)
            : OneOf<LoadoutId, CollectionGroupId>.FromT0(loadoutId);
        
        foreach (var sortOrderVariety in _sortOrderVarieties.Values)
        {
            // Reconcile the sort order for each variety
            var sortOrderId = await sortOrderVariety.GetOrCreateSortOrderFor(loadoutId, parentEntity, token);
            if (sortOrderId.HasValue)
                await sortOrderVariety.ReconcileSortOrder(sortOrderId.Value, token: token);
        }
    }
    
    protected async ValueTask CreateSortOrders(LoadoutId loadoutId, Optional<CollectionGroupId> collectionGroupId = default, CancellationToken token = default)
    {
        var parentEntity = collectionGroupId.HasValue
            ? OneOf<LoadoutId, CollectionGroupId>.FromT1(collectionGroupId.Value)
            : OneOf<LoadoutId, CollectionGroupId>.FromT0(loadoutId);
        
        foreach (var sortOrderVariety in _sortOrderVarieties.Values)
        {
            // Create the sort order for each variety
            _ = await sortOrderVariety.GetOrCreateSortOrderFor(loadoutId, parentEntity, token);
        }
    }

    protected async ValueTask DeleteSortOrders(LoadoutId loadoutId, Optional<CollectionGroupId> collectionGroupId = default, CancellationToken token = default)
    {
        var parentEntity = collectionGroupId.HasValue
            ? OneOf<LoadoutId, CollectionGroupId>.FromT1(collectionGroupId.Value)
            : OneOf<LoadoutId, CollectionGroupId>.FromT0(loadoutId);
        
        foreach (var sortOrderVariety in _sortOrderVarieties.Values)
        {
            // Older builds could leave more than one order per variety for the same owner.
            var sortOrders = SortOrder.FindByParentEntity(_connection.Db, parentEntity)
                .Where(sortOrder => sortOrder.SortOrderTypeId == sortOrderVariety.SortOrderVarietyId.Value)
                .ToArray();

            foreach (var sortOrder in sortOrders)
                await sortOrderVariety.DeleteSortOrder(sortOrder.SortOrderId, token: token);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ISortOrderVariety> GetSortOrderVarieties()
    {
        return _sortOrderVarieties.Values;
    }

    /// <inheritdoc />
    public void RegisterSortOrderVarieties(ISortOrderVariety[] sortOrderVarieties, IGame game)
    {
        _sortOrderVarieties = sortOrderVarieties.ToDictionary(variety => variety.SortOrderVarietyId)
            .ToFrozenDictionary();
        
        if (_sortOrderVarieties.Count > 0)
        {
            // Subscribe to changes in the sort orders
            SubscribeToChanges(game.NexusModsGameId.Value);
        }
    }

    protected void SubscribeToChanges(NexusModsGameId nexusModsGameId)
    {
        var compositeDisposable = new CompositeDisposable();
        var conn = _connection;
 
        
        // Listen to Loadouts additions/removals
        Loadout.ObserveAll(_connection)
            .StartWithEmpty()
            .FilterImmutable(l => l.Installation.GameId == nexusModsGameId)
            .ToObservable()
            .SubscribeAwait(this, static (changes, state, subscriptionToken) => state.RunHandler(subscriptionToken, async token =>
                {
                    foreach (var change in changes)
                    {
                        var loadoutId = change.Current.LoadoutId;
                        var parentEntity = loadoutId;

                        switch (change.Reason)
                        {
                            case ChangeReason.Add:
                                // Create the sort order for this loadout
                                // Might not be needed if the other subscription to loadout items handles it
                                await state.CreateSortOrders(loadoutId, token: token);
                                break;
                            case ChangeReason.Update:
                                // If loadout changes, we handle that in a separate subscription
                                break;
                            case ChangeReason.Remove:
                                // Remove the orphaned sort orders
                                await state.DeleteSortOrders(loadoutId, token: token);
                                break;
                        }
                    }
                }))
            .AddTo(compositeDisposable);
        
        
        // Listen to collection groups additions/removals
        CollectionGroup.ObserveAll(_connection)
            .StartWithEmpty()
            .FilterImmutable(cg => cg.AsLoadoutItemGroup().AsLoadoutItem().Loadout.Installation.GameId == nexusModsGameId)
            .ToObservable()
            .SubscribeAwait(this, static (changes, state, subscriptionToken) => state.RunHandler(subscriptionToken, async token =>
                {
                    foreach (var change in changes)
                    {
                        var collectionGroupId = change.Current.CollectionGroupId;
                        var loadoutId = change.Current.AsLoadoutItemGroup().AsLoadoutItem().LoadoutId;
                        var parentEntity = Optional.Some(collectionGroupId);

                        switch (change.Reason)
                        {
                            case ChangeReason.Add:
                                // Create the sort order for this collection group
                                // Might not be needed if the other subscription to loadout items handles it
                                await state.CreateSortOrders(loadoutId, parentEntity, token: token);
                                break;
                            case ChangeReason.Update:
                                // If collection group changes, we handle that in a separate subscription
                                break;
                            case ChangeReason.Remove:
                                // Remove the orphaned sort orders
                                await state.DeleteSortOrders(loadoutId, parentEntity, token: token);
                                break;
                        }
                    }
                }))
            .AddTo(compositeDisposable);
        

        // Listen to item additions/removals
        // TODO: consider making this Variant specific, to only listen to changes for the relevant items
        // TODO: listen to changes to Game files too
        SortOrderQueries.TrackLoadoutItemChanges(_connection, nexusModsGameId)
            .ToObservable()
            .SubscribeAwait(this, static (changes, state, subscriptionToken) => state.RunHandler(subscriptionToken, async token =>
            {
                // Filter out updates where nothing changed
                var filteredChanges = changes
                    .Where(change => change.Reason != ChangeReason.Update)
                    .ToList();
                if (filteredChanges.Count == 0) return;

                var loadouts = new HashSet<LoadoutId>();
                var collections = new Dictionary<CollectionGroupId, LoadoutId>();
                foreach (var change in filteredChanges)
                {
                    if (change.Reason == ChangeReason.Update)
                        continue;
                    
                    var loadoutId = change.Current.LoadoutId;
                    loadouts.Add(loadoutId);
                    
                    var collectionId = change.Current.CollectionId;
                    if (collectionId != 0)
                        collections[collectionId] = loadoutId;
                }
                
                // Update loadout sort orders
                foreach (var loadoutId in loadouts)
                {
                    await state.UpdateLoadOrders(loadoutId, token: token);
                }
                
                // Update collection sort orders
                foreach (var pair in collections)
                {
                    await state.UpdateLoadOrders(pair.Value, Optional.Some(pair.Key), token: token);
                }
            }))
            .AddTo(compositeDisposable);
        
        _subscription = compositeDisposable;
    }

    /// <summary>
    /// Runs a change handler unless the manager is disposed, and counts it as running until it ends,
    /// so that dispose can wait for it. The handler's token is cancelled by either the subscription
    /// or dispose.
    /// </summary>
    private async ValueTask RunHandler(CancellationToken subscriptionToken, Func<CancellationToken, ValueTask> handler)
    {
        lock (_handlerLock)
        {
            if (_disposed) return;
            _runningHandlers++;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(subscriptionToken, _disposeCts.Token);
            await handler(linked.Token);
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested || subscriptionToken.IsCancellationRequested)
        {
            // Shutting down: nothing to report.
        }
        finally
        {
            TaskCompletionSource? finished = null;
            lock (_handlerLock)
            {
                _runningHandlers--;
                if (_runningHandlers == 0) finished = _handlersFinished;
            }

            finished?.TrySetResult();
        }
    }

    /// <summary>
    /// Stops listening for changes, cancels the handlers that are running and waits for them to end.
    /// Safe to call more than once.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        var finished = BeginDispose();
        if (finished is null) return;

        try
        {
            await finished.WaitAsync(DisposeWaitTimeout);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Sort order updates were still running {Timeout} after shutdown started", DisposeWaitTimeout);
        }
    }

    /// <inheritdoc cref="DisposeAsync"/>
    public void Dispose()
    {
        var finished = BeginDispose();
        if (finished is null) return;

        if (!finished.Wait(DisposeWaitTimeout))
            _logger.LogWarning("Sort order updates were still running {Timeout} after shutdown started", DisposeWaitTimeout);
    }

    /// <summary>
    /// Marks the manager disposed, stops the subscriptions and cancels running handlers.
    /// Returns a task that completes when no handler is running, or null when an earlier dispose
    /// found nothing to wait for.
    /// </summary>
    private Task? BeginDispose()
    {
        Task finished;
        lock (_handlerLock)
        {
            if (_disposed) return _handlersFinished?.Task;
            _disposed = true;

            if (_runningHandlers == 0)
            {
                finished = Task.CompletedTask;
            }
            else
            {
                _handlersFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                finished = _handlersFinished.Task;
            }
        }

        _disposeCts.Cancel();
        _subscription?.Dispose();
        return finished;
    }
}


