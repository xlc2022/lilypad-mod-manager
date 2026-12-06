using Microsoft.Extensions.DependencyInjection;
using NexusMods.FileExtractor;
using NexusMods.Sdk.FileExtractor;
using NexusMods.Sdk.Settings;

namespace NexusMods.Backend.Tests.FileExtractor;

public class TemporaryFileManagerExTests : AFileExtractorTest
{
    [Test]
    public async Task DisposingOneManagerKeepsAnotherManagersFiles()
    {
        var settingsManager = ServiceProvider.GetRequiredService<ISettingsManager>();
        using var first = new TemporaryFileManagerEx(FileSystem, settingsManager);
        await using var folder = first.CreateFolder();

        // Another process (or test host) using the same configured temp folder exits.
        new TemporaryFileManagerEx(FileSystem, settingsManager).Dispose();

        await Assert.That(folder.Path.DirectoryExists()).IsTrue();
    }

    [Test]
    public async Task FoldersOfExitedProcessesAreRemovedOnStartup()
    {
        var settingsManager = ServiceProvider.GetRequiredService<ISettingsManager>();
        var sharedRoot = settingsManager.Get<FileExtractorSettings>().TempFolderLocation.ToPath(FileSystem);
        var stale = sharedRoot / $"{int.MaxValue}-{Guid.NewGuid():N}";
        FileSystem.CreateDirectory(stale);

        using var manager = new TemporaryFileManagerEx(FileSystem, settingsManager);

        await Assert.That(stale.DirectoryExists()).IsFalse();
    }
}
