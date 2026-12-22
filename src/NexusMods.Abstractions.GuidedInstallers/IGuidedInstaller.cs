using JetBrains.Annotations;
using NexusMods.Sdk.Jobs;

namespace NexusMods.Abstractions.GuidedInstallers;

/// <summary>
/// Interface for a guided installer.
/// </summary>
[PublicAPI]
public interface IGuidedInstaller : IDisposable
{
    /// <summary>
    /// Sets up the installer. Completes once the installer is ready for <see cref="RequestUserChoice"/>.
    /// </summary>
    /// <param name="name">Name of the installer.</param>
    /// <param name="cancellationToken">Cancels the installation.</param>
    public Task SetupInstaller(string name, CancellationToken cancellationToken);

    /// <summary>
    /// Cleans up the installer.
    /// </summary>
    public void CleanupInstaller();

    /// <summary>
    /// Requests the user for a choice.
    /// </summary>
    public Task<UserChoice> RequestUserChoice(GuidedInstallationStep installationStep, Percent progress, CancellationToken cancellationToken);
}
