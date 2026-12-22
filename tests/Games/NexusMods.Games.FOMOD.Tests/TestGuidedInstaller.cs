using NexusMods.Abstractions.GuidedInstallers;
using NexusMods.Sdk.Jobs;

namespace NexusMods.Games.FOMOD.Tests;

/// <summary>
/// Stands in for the options window and for the notifications. Accepts what is selected by default unless
/// <see cref="Choose"/> says otherwise.
/// </summary>
public class TestGuidedInstaller : IGuidedInstaller, IInstallerWarningReporter
{
    private int _openWindows;

    /// <summary>
    /// The steps that were shown, in order.
    /// </summary>
    public List<GuidedInstallationStep> ShownSteps { get; } = [];

    /// <summary>
    /// The highest number of windows that were open at the same time.
    /// </summary>
    public int MaxOpenWindows { get; private set; }

    public List<string> Problems { get; } = [];
    public bool WasGameVersionUnknown { get; private set; }

    public Func<GuidedInstallationStep, Task<UserChoice>> Choose { get; set; } = static step => Task.FromResult(Next(SelectedByDefault(step)));

    public static SelectedOption[] SelectedByDefault(GuidedInstallationStep step) => Select(step, static option => option.IsSelected);

    public static SelectedOption[] Named(GuidedInstallationStep step, params string[] names) => Select(step, option => names.Contains(option.Name));

    private static SelectedOption[] Select(GuidedInstallationStep step, Func<Option, bool> predicate) => step.Groups
        .SelectMany(group => group.Options.Where(predicate).Select(option => new SelectedOption(group.Id, option.Id)))
        .ToArray();

    public static UserChoice Next(params SelectedOption[] options) => new(new UserChoice.GoToNextStep(options));
    public static UserChoice Previous() => new(new UserChoice.GoToPreviousStep());
    public static UserChoice Cancel() => new(new UserChoice.CancelInstallation());

    public Task SetupInstaller(string name, CancellationToken cancellationToken)
    {
        MaxOpenWindows = Math.Max(MaxOpenWindows, Interlocked.Increment(ref _openWindows));
        return Task.CompletedTask;
    }

    public void CleanupInstaller() => Interlocked.Decrement(ref _openWindows);

    public Task<UserChoice> RequestUserChoice(GuidedInstallationStep installationStep, Percent progress, CancellationToken cancellationToken)
    {
        ShownSteps.Add(installationStep);
        return Choose(installationStep);
    }

    public void ReportInstallerProblems(string modName, IReadOnlyList<string> problems) => Problems.AddRange(problems);

    public void ReportUnknownGameVersion(string modName) => WasGameVersionUnknown = true;

    public void Dispose() { }
}
