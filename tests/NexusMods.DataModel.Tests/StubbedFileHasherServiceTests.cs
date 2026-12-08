using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Paths;
using NexusMods.StandardGameLocators.TestHelpers;
using NSubstitute;

namespace NexusMods.DataModel.Tests;

public class StubbedFileHasherServiceTests(IServiceProvider provider)
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OverlappingCallersGetTheSameFullyInitializedHashDatabase(int pausedBackup)
    {
        var backupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeBackup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backupCount = 0;
        var fileStore = Substitute.For<IFileStore>();
        fileStore.BackupFiles(Arg.Any<IEnumerable<ArchivedFileEntry>>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref backupCount) != pausedBackup) return Task.CompletedTask;
            backupStarted.SetResult();
            return resumeBackup.Task;
        });
        var service = new StubbedFileHasherService(provider, fileStore, provider.GetRequiredService<TemporaryFileManager>());

        var first = service.GetFileHashesDb().AsTask();
        try
        {
            // Let the second caller in before the pending version can be committed.
            var winner = await Task.WhenAny(first, backupStarted.Task).WaitAsync(TimeSpan.FromSeconds(30));
            if (winner == first) await first;
            backupStarted.Task.IsCompletedSuccessfully.Should().BeTrue();

            var second = service.GetFileHashesDb().AsTask();
            var returnedBeforeCommit = second.IsCompletedSuccessfully;
            resumeBackup.SetResult();
            var databases = await Task.WhenAll(first, second);

            returnedBeforeCommit.Should().BeFalse("neither caller should see a partially initialized database");
            backupCount.Should().Be(2, "each of the two versions should be imported only once");
            databases[0].Should().BeSameAs(databases[1]);
            service.Current.Should().BeSameAs(databases[0]);
            service.GetGameFiles((GameStore.Steam, [LocatorId.From("StubbedGameState.zip")]))
                .Select(file => file.Path.Path.ToString()).Should().BeEquivalentTo("config.ini", "Data/image.dds", "README.txt", "StubbedGame.exe");
            service.GetGameFiles((GameStore.Steam, [LocatorId.From("StubbedGameState_game_v2.zip")]))
                .Select(file => file.Path.Path.ToString()).Should().BeEquivalentTo("config.ini", "Data/image.dds", "Data/image2.dds", "README.txt", "StubbedGame.exe");
        }
        finally
        {
            resumeBackup.TrySetResult();
        }
    }
}
