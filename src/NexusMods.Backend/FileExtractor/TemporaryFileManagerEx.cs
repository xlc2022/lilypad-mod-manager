using System.Diagnostics;
using System.Globalization;
using NexusMods.Abstractions.FileExtractor;
using NexusMods.Sdk.Settings;
using NexusMods.Paths;
using NexusMods.Sdk.FileExtractor;

namespace NexusMods.FileExtractor;

/// <summary>
/// Variation of <see cref="TemporaryFileManager"/> with support for injecting settings via DI.
/// </summary>
/// <remarks>
/// The configured temp folder is shared by every process (the app, the CLI, test hosts), and
/// <see cref="TemporaryFileManager"/> deletes its whole base folder on dispose. Each instance therefore
/// works in its own sub-folder, so disposing one never deletes files another process is still using.
/// Sub-folders left behind by processes that are no longer running are removed on startup.
/// </remarks>
internal class TemporaryFileManagerEx : TemporaryFileManager
{
    public TemporaryFileManagerEx(IFileSystem fileSystem, ISettingsManager settingsManager)
        : this(fileSystem, settingsManager.Get<FileExtractorSettings>().TempFolderLocation.ToPath(fileSystem)) { }

    private TemporaryFileManagerEx(IFileSystem fileSystem, AbsolutePath sharedRoot)
        : base(fileSystem, basePath: CreateInstanceFolder(fileSystem, sharedRoot)) { }

    private static AbsolutePath CreateInstanceFolder(IFileSystem fileSystem, AbsolutePath sharedRoot)
    {
        DeleteFoldersOfExitedProcesses(fileSystem, sharedRoot);
        var name = string.Create(CultureInfo.InvariantCulture, $"{Environment.ProcessId}-{Guid.NewGuid():N}");
        return sharedRoot / name;
    }

    private static void DeleteFoldersOfExitedProcesses(IFileSystem fileSystem, AbsolutePath sharedRoot)
    {
        if (!fileSystem.DirectoryExists(sharedRoot)) return;

        foreach (var folder in fileSystem.EnumerateDirectories(sharedRoot, recursive: false))
        {
            var name = folder.FileName.ToString();
            var separator = name.IndexOf('-');
            if (separator <= 0) continue;
            if (!int.TryParse(name.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var processId)) continue;
            if (IsRunning(processId)) continue;

            try
            {
                fileSystem.DeleteDirectory(folder, recursive: true);
            }
            catch (Exception)
            {
                // Best effort: a folder that can't be removed now is retried on the next start.
            }
        }
    }

    private static bool IsRunning(int processId)
    {
        if (processId == Environment.ProcessId) return true;
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            // No process with this id.
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
