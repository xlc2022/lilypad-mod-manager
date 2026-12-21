namespace NexusMods.Abstractions.GC;

/// <summary>
/// Utility for running the garbage collection process.
/// </summary>
/// <remarks>
/// The garbage collector deletes every stored file that no record in the database uses. Code that stores files, or
/// relies on files that are already stored, and saves the records that use them afterwards must hold the garbage
/// collector off with <see cref="HoldOffAsync"/> until the records are saved.
/// </remarks>
public interface IGarbageCollectorRunner
{
    /// <summary>
    /// Starts the garbage collector. While it is held off, this only requests a run, which happens when the last
    /// holder is done.
    /// </summary>
    void Run();
    
    /// <summary>
    /// Runs the Garbage Collector asynchronously. See <see cref="Run"/> for what happens while it is held off.
    /// </summary>
    Task RunAsync();

    /// <summary>
    /// Runs the Garbage Collector in the specified mode.
    /// </summary>
    /// <param name="gcRunMode">The mode to run the GC in.</param>
    // ReSharper disable once InconsistentNaming
    Task RunWithMode(GarbageCollectorRunMode gcRunMode);

    /// <summary>
    /// Keeps the garbage collector from running until the result is disposed. Waits for a run that is in progress.
    /// </summary>
    /// <remarks>
    /// Can be nested and used by several operations at once. Declare it before the transaction that saves the records.
    /// If a run was requested in the meantime, disposing the last one runs the garbage collector; a failure of that
    /// run is logged, because it isn't a failure of the operation that held it off.
    /// </remarks>
    ValueTask<IAsyncDisposable> HoldOffAsync(CancellationToken cancellationToken = default);
}
