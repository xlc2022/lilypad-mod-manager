using JetBrains.Annotations;

namespace NexusMods.Sdk.Jobs;

[PublicAPI]
public interface IJobDefinition
{
    /// <summary>
    /// Gets whether this job supports pausing and resuming.
    /// When false, calls to <see cref="IJobMonitor.Pause(NexusMods.Sdk.Jobs.JobId)"/> will cancel the job instead.
    /// </summary>
    bool SupportsPausing => false;

    /// <summary>
    /// Gets whether the code that starts this job always tells the user when the job fails.
    /// When true, the job monitor logs a failure as a warning, because the app shows every logged error to the user.
    /// </summary>
    bool IsFailureReportedByCaller => false;

    /// <summary>
    /// Get the job state data for external access. Returns null if job has no externally visible state.
    /// </summary>
    IPublicJobStateData? GetJobStateData() => null;
}

/// <summary>
/// A typed job definition that returns a result
/// </summary>
[PublicAPI]
public interface IJobDefinition<TResultType> : IJobDefinition
    where TResultType : notnull;

/// <summary>
/// A job definition that can be started with instance method
/// </summary>
[PublicAPI]
public interface IJobDefinitionWithStart<in TParent, TResultType> : IJobDefinition<TResultType>
    where TParent : IJobDefinition<TResultType>
    where TResultType : notnull
{
    /// <summary>
    /// Starts the job
    /// </summary>
    /// <param name="context">The job context</param>
    ValueTask<TResultType> StartAsync(IJobContext<TParent> context);
}
