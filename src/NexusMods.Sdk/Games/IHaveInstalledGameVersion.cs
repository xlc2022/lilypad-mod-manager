namespace NexusMods.Sdk.Games;

/// <summary>
/// Opts into reading the game version directly from the installation for display and setup file comparison.
/// </summary>
public interface IHaveInstalledGameVersion
{
    /// <summary>Reads the installed version without using store metadata or changing sync state.</summary>
    string ReadInstalledGameVersion(GameInstallation installation);

    /// <summary>Compares two labels using the game's version numbering convention.</summary>
    bool InstalledGameVersionsMatch(string exported, string installed);
}
