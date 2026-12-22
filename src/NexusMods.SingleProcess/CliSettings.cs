using Microsoft.Extensions.DependencyInjection;
using NexusMods.Sdk.Settings;
using NexusMods.Paths;

namespace NexusMods.SingleProcess;

/// <summary>
/// Settings for the CLI server.
/// </summary>
public class CliSettings() : ISettings
{
    /// <inheritdoc />
    public static ISettingsBuilder Configure(ISettingsBuilder settingsBuilder)
    {
        // Not saved: the folder depends on the user and the machine
        return settingsBuilder.ConfigureDefault(CreateDefault).ConfigureBackend(StorageBackendOptions.Disable);
    }

    /// <summary>
    /// Default constructor for the settings
    /// </summary>
    /// <param name="provider"></param>
    /// <returns></returns>
    private static CliSettings CreateDefault(IServiceProvider provider)
    {
        var fs = provider.GetRequiredService<IFileSystem>();
        var directory = fs.OS.MatchPlatform(
            () => fs.GetKnownPath(KnownPath.LocalApplicationDataDirectory).Combine("LilypadModManager"),
            () => fs.GetKnownPath(KnownPath.XDG_RUNTIME_DIR),
            () => fs.GetKnownPath(KnownPath.ApplicationDataDirectory).Combine("LilypadModManager")
        );

        return new CliSettings
        {
            SyncFile = directory.Combine("LilypadModManager-sync_file.sync"),
        };
    }

    /// <summary>
    /// The path to the sync file, this file is used to publish the process id of the main process, and the TCP port it's listening on.
    /// </summary>
    public AbsolutePath SyncFile { get; set; } = default!;
    
}
