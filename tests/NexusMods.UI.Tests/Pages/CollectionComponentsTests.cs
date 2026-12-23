using Avalonia.Threading;
using FluentAssertions;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.App.UI.Pages.CollectionDownload;
using NexusMods.Sdk.Jobs;
using R3;

namespace NexusMods.UI.Tests.Pages;

public class CollectionComponentsTests(IServiceProvider provider) : AUiTest(provider)
{
    [Theory]
    [InlineData(JobStatus.None, true)]
    [InlineData(JobStatus.Created, false)]
    [InlineData(JobStatus.Running, false)]
    [InlineData(JobStatus.Paused, false)]
    [InlineData(JobStatus.Completed, true)]
    [InlineData(JobStatus.Cancelled, true)]
    [InlineData(JobStatus.Failed, true)]
    public async Task AModCanBeDownloadedAgainUnlessADownloadIsActive(JobStatus status, bool canDownload)
    {
        await OnUi(() =>
        {
            using var action = new CollectionComponents.NexusModsDownloadAction(
                default(CollectionDownloadNexusMods.ReadOnly),
                Observable.Return(status),
                Observable.Return(false)
            );
            using var activation = action.Activate();
            Dispatcher.UIThread.RunJobs();

            action.CommandDownload.CanExecute().Should().Be(canDownload);
        });
    }

    [Fact]
    public async Task AModCannotBeInstalledWhileItIsBeingInstalled()
    {
        await OnUi(() =>
        {
            var isInstalled = new BehaviorSubject<bool>(false);
            var isInstalling = new BehaviorSubject<bool>(false);
            using var action = new CollectionComponents.InstallAction(default(CollectionDownload.ReadOnly), isInstalled, isInstalling);
            using var activation = action.Activate();
            Dispatcher.UIThread.RunJobs();
            action.CommandInstall.CanExecute().Should().BeTrue();

            isInstalling.OnNext(true);
            Dispatcher.UIThread.RunJobs();
            action.CommandInstall.CanExecute().Should().BeFalse();

            // A failed installation can be tried again
            isInstalling.OnNext(false);
            Dispatcher.UIThread.RunJobs();
            action.CommandInstall.CanExecute().Should().BeTrue();
        });
    }
}
