namespace NexusMods.Games.FOMOD;

/// <summary>
/// Lets one installation at a time ask the user for options, so that the windows of several installations appear one
/// after another.
/// </summary>
internal sealed class GuidedInstallerQueue
{
    private readonly SemaphoreSlim _semaphore = new(initialCount: 1, maxCount: 1);

    /// <summary>
    /// Waits for the turn, which ends when the result is disposed.
    /// </summary>
    public async Task<IDisposable> WaitForTurn(CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);
        return new Turn(_semaphore);
    }

    private sealed class Turn(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }
}
