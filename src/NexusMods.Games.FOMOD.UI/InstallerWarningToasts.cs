using JetBrains.Annotations;
using NexusMods.Abstractions.GuidedInstallers;
using NexusMods.Games.FOMOD.UI.Resources;
using NexusMods.UI.Sdk;

namespace NexusMods.Games.FOMOD.UI;

/// <summary>
/// Shows installer warnings as notifications in the main window.
/// </summary>
[UsedImplicitly]
public sealed class InstallerWarningToasts(IWindowNotificationService notificationService) : IInstallerWarningReporter
{
    private static readonly TimeSpan Expiration = TimeSpan.FromSeconds(15);

    public void ReportInstallerProblems(string modName, IReadOnlyList<string> problems) => notificationService.ShowToast(
        string.Format(Language.InstallerWarning_Problems, modName, string.Join(Environment.NewLine, problems)),
        ToastNotificationVariant.Failure,
        Expiration
    );

    public void ReportUnknownGameVersion(string modName) => notificationService.ShowToast(
        string.Format(Language.InstallerWarning_UnknownGameVersion, modName),
        expiration: Expiration
    );
}
