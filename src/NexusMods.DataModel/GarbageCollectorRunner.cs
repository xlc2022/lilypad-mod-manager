using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.GC;
using NexusMods.Sdk.Settings;
using NexusMods.App.GarbageCollection.DataModel;
using NexusMods.CrossPlatform;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk;

namespace NexusMods.DataModel;

/// <inheritdoc />
public class GarbageCollectorRunner(ISettingsManager settings, NxFileStore store, IConnection connection, ILogger<GarbageCollectorRunner> logger) : IGarbageCollectorRunner
{
    private readonly DataModelSettings _settings = settings.Get<DataModelSettings>();
    private readonly NxFileStore _store = store;
    private readonly IConnection _connection = connection;
    private readonly ILogger<GarbageCollectorRunner> _logger = logger;

    // Guards the fields below. A run only starts without holders, and a holder only starts without a run.
    private readonly object _stateLock = new();
    private int _holders;
    private bool _isRunRequested;
    private TaskCompletionSource? _currentRun;

    /// <inheritdoc />
    public void Run()
    {
        TaskCompletionSource thisRun;
        lock (_stateLock)
        {
            while (_currentRun is not null) Monitor.Wait(_stateLock);

            if (_holders > 0)
            {
                _isRunRequested = true;
                return;
            }

            _isRunRequested = false;
            thisRun = _currentRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            RunGarbageCollector.Do(logger, _settings.ArchiveLocations, _store, _connection);
        }
        finally
        {
            lock (_stateLock)
            {
                _currentRun = null;
                Monitor.PulseAll(_stateLock);
            }

            thisRun.SetResult();
        }
    }

    /// <inheritdoc />
    public async ValueTask<IAsyncDisposable> HoldOffAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task currentRun;
            lock (_stateLock)
            {
                if (_currentRun is null)
                {
                    _holders++;
                    return new Holder(this);
                }

                currentRun = _currentRun.Task;
            }

            await currentRun.WaitAsync(cancellationToken);
        }
    }

    private async ValueTask ReleaseHolder()
    {
        lock (_stateLock)
        {
            _holders--;
            if (_holders > 0 || !_isRunRequested) return;
        }

        try
        {
            await RunAsync();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to clean up the file store");
        }
    }

    private sealed class Holder(GarbageCollectorRunner runner) : IAsyncDisposable
    {
        private int _isDisposed;

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _isDisposed, 1) == 0 ? runner.ReleaseHolder() : ValueTask.CompletedTask;
    }
    
    /// <inheritdoc />
    public Task RunAsync()
    {
        return Task.Run(Run);
    }
    
    /// <inheritdoc />
    public async Task RunWithMode(GarbageCollectorRunMode gcRunMode)
    {
        switch (gcRunMode)
        {
            case GarbageCollectorRunMode.RunSynchronously:
                Run();
                break;
            case GarbageCollectorRunMode.RunAsyncInBackground:
                RunAsync().FireAndForget(_logger);
                break;
            case GarbageCollectorRunMode.RunAsynchronously:
                await RunAsync();
                break;
            case GarbageCollectorRunMode.DoNotRun:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(gcRunMode), gcRunMode, null);
        }
    }
}
