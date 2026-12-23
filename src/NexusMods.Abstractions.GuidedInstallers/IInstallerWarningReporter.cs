using JetBrains.Annotations;

namespace NexusMods.Abstractions.GuidedInstallers;

/// <summary>
/// Tells the user about problems of a mod that was installed anyway.
/// </summary>
[PublicAPI]
public interface IInstallerWarningReporter
{
    /// <summary>
    /// The mod's own installer reported problems, such as files it names that aren't in the archive.
    /// </summary>
    void ReportInstallerProblems(string modName, IReadOnlyList<string> problems);

    /// <summary>
    /// The mod's own installer asked for the game version, which isn't known.
    /// </summary>
    void ReportUnknownGameVersion(string modName);
}
