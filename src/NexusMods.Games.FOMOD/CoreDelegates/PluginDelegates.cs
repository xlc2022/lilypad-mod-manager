using FomodInstaller.Interface;
using NexusMods.Paths;
using NexusMods.Sdk.Games;

namespace NexusMods.Games.FOMOD.CoreDelegates;

/// <summary>
/// Answers which files the user has. Scripts call them plugins, but ask for any kind of file, relative to the folder the
/// mod is installed into.
/// </summary>
/// <remarks>
/// See this for usages: https://github.com/Nexus-Mods/fomod-installer/blob/bfd8d4dee8e6e75c450d1b8bb5f66f243ab5d1ca/InstallScripting/XmlScript/PluginCondition.cs#L99-L105
/// </remarks>
public class PluginDelegates : IPluginDelegates
{
    private readonly GamePath _installationPath;
    private readonly InstalledFiles _installedFiles;

    public PluginDelegates(GamePath installationPath, InstalledFiles installedFiles)
    {
        _installationPath = installationPath;
        _installedFiles = installedFiles;
    }

    /// <summary>
    /// Returns an array of all plugins filtered using <paramref name="activeOnly"/>.
    /// </summary>
    public Task<string[]> GetAll(bool activeOnly)
    {
        var files = activeOnly ? _installedFiles.Active : _installedFiles.Present;
        return Task.FromResult(files
            .Where(path => path.LocationId == _installationPath.LocationId && path.Path.InFolder(_installationPath.Path))
            .Select(path => path.Path.RelativeTo(_installationPath.Path).ToString())
            .ToArray());
    }

    /// <summary>
    /// Checks whether the plugin at <paramref name="pluginName"/> is one of the game's files or belongs to an enabled mod.
    /// </summary>
    public Task<bool> IsActive(string pluginName) => Task.FromResult(_installedFiles.Active.Contains(ToGamePath(pluginName)));

    /// <summary>
    /// Checks whether the plugin file at <paramref name="pluginName"/> exists, even if its mod is disabled.
    /// </summary>
    public Task<bool> IsPresent(string pluginName) => Task.FromResult(_installedFiles.Present.Contains(ToGamePath(pluginName)));

    private GamePath ToGamePath(string pluginName)
    {
        // Scripts reach files next to the installation folder with `..`, such as `..\skse64_loader.exe` from `Data`
        var parts = new List<string>();
        foreach (var part in $"{_installationPath.Path}/{pluginName}".Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            }
            else if (part != ".")
            {
                parts.Add(part);
            }
        }

        return new GamePath(_installationPath.LocationId, RelativePath.FromUnsanitizedInput(string.Join('/', parts)));
    }
}
