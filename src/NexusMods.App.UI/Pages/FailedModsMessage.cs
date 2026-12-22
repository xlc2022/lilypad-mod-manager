using NexusMods.App.UI.Overlays.Generic.MessageBox.Ok;
using NexusMods.Collections;

namespace NexusMods.App.UI.Pages;

/// <summary>
/// Shows one message that lists every mod something failed for, and why.
/// </summary>
internal static class FailedModsMessage
{
    public static Task Show(IServiceProvider serviceProvider, string title, string description, IReadOnlyCollection<FailedMod> failures)
    {
        return MessageBoxOkViewModel.Show(serviceProvider, title, Format(description, failures));
    }

    internal static string Format(string description, IReadOnlyCollection<FailedMod> failures)
    {
        var lines = failures
            .OrderBy(static failure => failure.Name, StringComparer.OrdinalIgnoreCase)
            .Select(static failure => $"• {failure.Name}: {failure.Reason}");

        return $"{description}{Environment.NewLine}{Environment.NewLine}{string.Join(Environment.NewLine, lines)}";
    }
}
