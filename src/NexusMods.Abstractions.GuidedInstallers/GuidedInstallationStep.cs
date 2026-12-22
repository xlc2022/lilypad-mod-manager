using JetBrains.Annotations;
using NexusMods.Abstractions.GuidedInstallers.ValueObjects;

namespace NexusMods.Abstractions.GuidedInstallers;

/// <summary>
/// Represents a single step during installation.
/// </summary>
[PublicAPI]
public record GuidedInstallationStep
{
    /// <summary>
    /// Gets the unique identifier of the step.
    /// </summary>
    public required StepId Id { get; init; }

    /// <summary>
    /// Gets the name of the step.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Gets the position of the step among all steps of the installer, including the ones that aren't shown.
    /// </summary>
    public int Index { get; init; }

    /// <summary>
    /// Gets one or multiple option groups.
    /// </summary>
    public required OptionGroup[] Groups { get; init; }

    /// <summary>
    /// Gets whether or not there is a previous step.
    /// </summary>
    public bool HasPreviousStep { get; init; }

    /// <summary>
    /// Gets whether or not there is a next step.
    /// </summary>
    public bool HasNextStep { get; init; }
}
