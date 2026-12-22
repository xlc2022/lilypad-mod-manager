using System.Text.Json;
using CliWrap;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Cli;
using NexusMods.Abstractions.FileExtractor;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Sdk.Settings;
using NexusMods.CrossPlatform;
using NexusMods.DataModel;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk.FileExtractor;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.App.Commandline;

/// <summary>
///     These verbs are used in cleaning up unneeded data related to the application.
///     Namely, Garbage Collection tasks.
/// </summary>
internal static class CleanupVerbs
{
    // ReSharper disable once UnusedMethodReturnValue.Global
    internal static IServiceCollection AddCleanupVerbs(this IServiceCollection services) =>
        services.AddVerb(() => UninstallApp);
    
    [Verb("uninstall-app", "Uninstall the application and revert games to their original state")]
    private static async Task<int> UninstallApp(
        [Injected] IRenderer renderer,
        [Injected] IConnection conn,
        [Injected] ISettingsManager settingsManager,
        [Injected] IFileSystem fileSystem,
        [Injected] ISynchronizerService syncService,
        [Injected] IGameRegistry gameRegistry)
    {
        // Step 1: Revert the managed games to their original state
        if (!await RevertGames(renderer, conn.Db, gameRegistry, syncService))
        {
            // The backups and mods are still needed to revert the game
            await renderer.Text("Lilypad was not uninstalled and none of its files were deleted. Fix the problem above (for example, close the game) and try again.");
            return 1;
        }

        // Step 2: Delete application-specific directories
        var exitCode = 1;
        try
        {
            /*
                Note (Sewer): There's a possibility some data may be left behind if
                the user manually modified the logging configuration to point
                their logs outside of the regular 'Logs' folder.

                Specifically, the historical logs may use Layout Renderers
                https://nlog-project.org/config/?tab=layout-renderers that
                are other than {##}. Resolving these on our end would be hard.
            */
            var dataModelSettings = settingsManager.Get<DataModelSettings>();
            var fileExtractorSettings = settingsManager.Get<FileExtractorSettings>();
            var loggingSettings = settingsManager.Get<LoggingSettings>();
            var appFiles = (AbsolutePath[])
            [
                loggingSettings.MainProcessLogFilePath.ToPath(fileSystem),
                loggingSettings.SlimProcessLogFilePath.ToPath(fileSystem),
            ];

            var appDirectories = (AbsolutePath[])
            [
                dataModelSettings.MnemonicDBPath.ToPath(fileSystem),
                fileExtractorSettings.TempFolderLocation.ToPath(fileSystem),
                LoggingSettings.GetLogBaseFolder(OSInformation.Shared, fileSystem),

                // The DataModel folder.
                DataModelSettings.GetStandardDataModelFolder(fileSystem),

                // Local Application Data (where all app files default to).
                DataModelSettings.GetLocalApplicationDataDirectory(fileSystem),
            ];

            var storageFolders = dataModelSettings.ArchiveLocations.Select(path => path.ToPath(fileSystem)).ToArray();
            var files = appFiles.Concat(storageFolders.SelectMany(StorageFolder.FindOwnFiles)).ToArray();

            var isDeleted = true;
            if (fileSystem.OS.IsUnix())
                isDeleted = await DeleteRemainingFilesUnix(renderer, files, appDirectories, storageFolders);
            else
                await DeleteRemainingFilesWindows(files, appDirectories, storageFolders);

            if (isDeleted)
            {
                await renderer.Text("Application uninstalled successfully");
                exitCode = 0;
            }
            else
            {
                await renderer.Text("Your games were reverted, but some of Lilypad's files could not be deleted. Delete them yourself, they are listed above.");
            }
        }
        catch (Exception ex)
        {
            await renderer.Error(ex, "Error deleting application directories: {0}", ex.Message);
        }

        // The database is gone, so the app can't go on
        Environment.Exit(exitCode);
        return exitCode;
    }

    /// <summary>
    /// Reverts every managed game that is still installed. Returns false if one of them couldn't be reverted.
    /// </summary>
    internal static async Task<bool> RevertGames(IRenderer renderer, IDb db, IGameRegistry gameRegistry, ISynchronizerService syncService)
    {
        var isReverted = true;
        foreach (var loadout in Loadout.All(db).DistinctBy(static loadout => loadout.InstallationId).ToArray())
        {
            var name = loadout.Game.DisplayName;
            if (!gameRegistry.TryGetGameInstallation(loadout, out var installation))
            {
                await renderer.Text("Skipped {0}: it is no longer installed at {1}, so there is nothing to revert", name, loadout.Installation.Path);
                continue;
            }

            try
            {
                await syncService.UnManage(installation, false);
                await renderer.Text("Reverted {0} to its original state", name);
            }
            catch (Exception ex)
            {
                isReverted = false;
                await renderer.Error(ex, "Error reverting {0}: {1}", name, ex.Message);
            }
        }

        return isReverted;
    }

    internal static async Task<bool> DeleteRemainingFilesUnix(IRenderer renderer, AbsolutePath[] files, AbsolutePath[] folders, AbsolutePath[] foldersIfEmpty)
    {
        var isDeleted = await DeleteFilesUnix(renderer, files);
        isDeleted &= await DeleteDirectoriesUnix(renderer, folders);

        var empty = foldersIfEmpty.Where(static folder => folder.DirectoryExists() && !Directory.EnumerateFileSystemEntries(folder.ToString()).Any()).ToArray();
        return isDeleted & await DeleteDirectoriesUnix(renderer, empty);
    }

    private static async Task DeleteRemainingFilesWindows(AbsolutePath[] files, AbsolutePath[] folders, AbsolutePath[] foldersIfEmpty)
    {
        var list = new
        {
            Files = files.Select(static path => path.ToString()),
            Folders = folders.Select(static path => path.ToString()),
            FoldersIfEmpty = foldersIfEmpty.Select(static path => path.ToString()),
        };
        var listPath = Path.Combine(Path.GetTempPath(), "lilypad-uninstall.json");
        await File.WriteAllTextAsync(listPath, JsonSerializer.Serialize(list));

        // The script ends this process, so that no file is in use any more. It is beside our current EXE.
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "uninstall-helper.ps1");
        await Cli.Wrap("powershell")
            .WithArguments(["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath, "-ListPath", listPath])
            .ExecuteAsync();
    }

    private static async Task<bool> DeleteDirectoriesUnix(IRenderer renderer, IEnumerable<AbsolutePath> appDirectories)
    {
        var isDeleted = true;
        foreach (var directory in appDirectories)
        {
            if (!directory.DirectoryExists())
                continue;

            try
            {
                directory.DeleteDirectory(recursive: true);
                await renderer.Text("Deleted directory: {0}", directory);
            }
            catch (Exception e)
            {
                isDeleted = false;
                await renderer.Error(e, "Failed to delete directory: {0}", directory); 
            }
        }

        return isDeleted;
    }

    private static async Task<bool> DeleteFilesUnix(IRenderer renderer, AbsolutePath[] appFiles)
    {
        var isDeleted = true;
        foreach (var appFile in appFiles)
        {
            if (!appFile.FileExists)
                continue;

            try
            {
                appFile.Delete();
                await renderer.Text("Deleted file: {0}", appFile);
            }
            catch (Exception e)
            {
                isDeleted = false;
                await renderer.Error(e, "Failed to delete file: {0}", appFile); 
            }
        }

        return isDeleted;
    }
}
