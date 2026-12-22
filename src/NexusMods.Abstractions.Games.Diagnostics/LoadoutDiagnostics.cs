using JetBrains.Annotations;

namespace NexusMods.Abstractions.Diagnostics;

/// <summary>
/// What is known about the health of a loadout.
/// </summary>
/// <param name="State">How far the check got. Only <see cref="LoadoutDiagnosticsState.Completed"/> without diagnostics means the loadout is healthy.</param>
/// <param name="Diagnostics">The problems found. While checking, these are the ones of the previous check.</param>
[PublicAPI]
public record LoadoutDiagnostics(LoadoutDiagnosticsState State, Diagnostic[] Diagnostics);

/// <summary>
/// State of the check of a loadout.
/// </summary>
[PublicAPI]
public enum LoadoutDiagnosticsState
{
    /// <summary>
    /// The check is still running.
    /// </summary>
    Checking,

    /// <summary>
    /// Every check ran.
    /// </summary>
    Completed,

    /// <summary>
    /// At least one check failed, so there may be problems that weren't found.
    /// </summary>
    Failed,
}
