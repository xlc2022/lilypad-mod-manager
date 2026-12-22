using System.Collections.Frozen;
using System.Reactive.Linq;
using DynamicData;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Diagnostics;
using NexusMods.Abstractions.Diagnostics.Emitters;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Loadouts;
using R3;
using CompositeDisposable = R3.CompositeDisposable;
using GameInstallMetadata = NexusMods.Sdk.Games.GameInstallMetadata;

namespace NexusMods.DataModel.Diagnostics;

/// <inheritdoc/>
[UsedImplicitly]
internal sealed class DiagnosticManager : IDiagnosticManager
{
    private readonly ILogger<DiagnosticManager> _logger;

    private static readonly object Lock = new();
    private readonly SourceCache<BehaviorSubject<LoadoutDiagnostics>, LoadoutId> _observableCache = new(_ => throw new NotSupportedException());

    private bool _isDisposed;
    private readonly CompositeDisposable _compositeDisposable = new();
    private readonly IConnection _connection;

    public DiagnosticManager(ILogger<DiagnosticManager> logger, IConnection connection)
    {
        _logger = logger;
        _connection = connection;
    }

    public IObservable<LoadoutDiagnostics> GetLoadoutDiagnostics(LoadoutId loadoutId)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, typeof(DiagnosticManager));

        lock (Lock)
        {
            var existingObservable = _observableCache.Lookup(loadoutId);
            if (existingObservable.HasValue) return existingObservable.Value.AsSystemObservable();

            var subject = new BehaviorSubject<LoadoutDiagnostics>(new LoadoutDiagnostics(LoadoutDiagnosticsState.Checking, []));

            var subscription = LoadoutQueries2.RevisionsWithChildUpdates(_connection, loadoutId)
                .ToObservable()
                .Debounce(TimeSpan.FromMilliseconds(250))
                .SubscribeAwait(async (_, cancellationToken) =>
                    {
                        subject.OnNext(new LoadoutDiagnostics(LoadoutDiagnosticsState.Checking, subject.Value.Diagnostics));

                        var result = await Check(cancellationToken);

                        // A newer check is running, and publishes its own result
                        if (!cancellationToken.IsCancellationRequested) subject.OnNext(result);
                    },
                    AwaitOperation.Switch
                );

            _compositeDisposable.Add(subscription);
            _compositeDisposable.Add(subject);
            _observableCache.Edit(updater => updater.AddOrUpdate(subject, loadoutId));
            return subject.AsSystemObservable();
        }

        async ValueTask<LoadoutDiagnostics> Check(CancellationToken cancellationToken)
        {
            var db = _connection.Db;
            var loadout = Loadout.Load(db, loadoutId);
            if (!loadout.IsValid()) return new LoadoutDiagnostics(LoadoutDiagnosticsState.Completed, []);

            try
            {
                return await GetLoadoutDiagnostics(loadout, cancellationToken);
            }
            catch (Exception e)
            {
                if (!cancellationToken.IsCancellationRequested) _logger.LogError(e, "Exception while diagnosing loadout {Loadout}", loadout.Name);
                return new LoadoutDiagnostics(LoadoutDiagnosticsState.Failed, []);
            }
        }
    }

    private async Task<LoadoutDiagnostics> GetLoadoutDiagnostics(Loadout.ReadOnly loadout, CancellationToken cancellationToken)
    {
        var diagnosticEmitters = loadout.InstallationInstance.GetGame().DiagnosticEmitters;
        
        var db = _connection.Db;
        var synchronizer = loadout.InstallationInstance.GetGame().Synchronizer;
        var metaData = loadout.Installation;
        var hasPreviousLoadout = GameInstallMetadata.LastSyncedLoadoutTransaction.TryGetValue(metaData, out var lastId);

        var lastScannedDiskState = await Task.Run(() => synchronizer.GetLastScannedDiskState(metaData), cancellationToken);
        
        var previousDiskState = hasPreviousLoadout ?
            await Task.Run(() => synchronizer.GetPreviouslyAppliedDiskState(metaData), cancellationToken) : 
            lastScannedDiskState;
        
        var baseSyncTree = synchronizer.BuildSyncTree(lastScannedDiskState, previousDiskState, loadout);
        var syncTree = baseSyncTree.ToFrozenDictionary();
        
        List<Diagnostic> diagnostics = [];
        var hasFailed = false;

        await Parallel.ForEachAsync(diagnosticEmitters.OfType<ILoadoutDiagnosticEmitter>(), cancellationToken, async (emitter, token) =>
        {
            var start = DateTimeOffset.UtcNow;

            try
            {
                await foreach (var diagnostic in emitter.Diagnose(loadout, syncTree, token))
                {
                    lock(diagnostics)
                    {
                        diagnostics.Add(diagnostic);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // ignore
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Exception in emitter {Emitter}", emitter.GetType());
                Volatile.Write(ref hasFailed, true);
            }
            finally
            {
                var end = DateTimeOffset.UtcNow;
                var duration = end - start;
                _logger.LogTrace("Emitter {Emitter} took {Duration} ms", emitter.GetType(), duration.TotalMilliseconds);
            }
        });

        var flattened = diagnostics
            .OrderByDescending(x => x.Severity)
            .ThenBy(x => x.Id)
            .ToArray();

        return new LoadoutDiagnostics(hasFailed ? LoadoutDiagnosticsState.Failed : LoadoutDiagnosticsState.Completed, flattened);
    }

    public IObservable<(int NumSuggestions, int NumWarnings, int NumCritical)> CountDiagnostics(LoadoutId loadoutId)
    {
        return GetLoadoutDiagnostics(loadoutId)
            .Select(result =>
            {
                int numSuggestions = 0, numWarnings = 0, numCritical = 0;
                foreach (var diagnostic in result.Diagnostics)
                {
                    switch (diagnostic.Severity)
                    {
                        case DiagnosticSeverity.Suggestion:
                            numSuggestions += 1;
                            break;
                        case DiagnosticSeverity.Warning:
                            numWarnings += 1;
                            break;
                        case DiagnosticSeverity.Critical:
                            numCritical += 1;
                            break;
                        default: break;
                    }
                }

                return (numSuggestions, numWarnings, numCritical);
            });
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        lock (Lock)
        {
            _compositeDisposable.Dispose();
            _observableCache.Dispose();
        }
    }
}
