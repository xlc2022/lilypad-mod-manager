using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Backend.Process;
using NexusMods.Backend.Tests.FileExtractor;
using NexusMods.Paths;

namespace NexusMods.Backend.Tests;

public class ProcessLogTests : AFileExtractorTest
{
    [Test]
    public async Task OnlyOldProcessLogsAreDeleted()
    {
        await using var folder = TemporaryFileManager.CreateFolder();
        var now = DateTime.UtcNow;
        await Write("old.stdout.log", now - TimeSpan.FromDays(8));
        await Write("old.txt", now - TimeSpan.FromDays(8));
        await Write("recent.stdout.log", now - TimeSpan.FromDays(6));

        ProcessRunner.DeleteOldProcessLogs(NullLogger.Instance, folder, deleteBefore: now - TimeSpan.FromDays(7));

        await Assert.That(folder.Path.EnumerateFiles().Select(file => file.FileName).Order()).IsEquivalentTo(new[] { "old.txt", "recent.stdout.log" });

        async Task Write(string name, DateTime time)
        {
            var path = folder.Path / name;
            await path.WriteAllTextAsync("test");
            File.SetLastWriteTimeUtc(path.ToString(), time);
        }
    }
}
