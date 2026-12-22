using System.Reactive.Concurrency;
using Avalonia.Threading;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.App.UI.Overlays;
using NexusMods.App.UI.Overlays.Login;
using NexusMods.Backend.Jobs;
using NexusMods.Sdk.Jobs;
using ReactiveUI;

namespace NexusMods.UI.Tests.Overlays;

[CollectionDefinition(nameof(NexusLoginOverlayServiceTests), DisableParallelization = true)]
public class NexusLoginOverlayServiceTestCollection;

[Collection(nameof(NexusLoginOverlayServiceTests))]
public class NexusLoginOverlayServiceTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task WorkerJobCompletionClosesTheLoginOverlayOnTheUiThread()
    {
        using var jobs = new JobMonitor(NullLogger<JobMonitor>.Instance);
        using var job = new LoginJob();
        var controller = new OverlayController();
        var service = new NexusLoginOverlayService(controller, jobs);
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedOnUiThread = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        controller.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(OverlayController.CurrentOverlay) || controller.CurrentOverlay is not NexusLoginOverlayViewModel overlay)
                return;

            overlay.PropertyChanged += (_, overlayArgs) =>
            {
                if (overlayArgs.PropertyName == nameof(overlay.Status) && overlay.Status == Status.Closed)
                    closedOnUiThread.TrySetResult(Dispatcher.UIThread.CheckAccess());
            };
            opened.TrySetResult();
        };

        // The hosted service starts before Avalonia installs the ReactiveUI scheduler.
        var originalScheduler = RxApp.MainThreadScheduler;
        try
        {
            RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
            await service.StartAsync(CancellationToken.None);
        }
        finally
        {
            RxApp.MainThreadScheduler = originalScheduler;
        }

        try
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var runningJob = jobs.Begin<LoginJob, bool>(job, _ => new ValueTask<bool>(completion.Task));
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
            completion.SetResult(true);
            await runningJob;

            var closedOnUi = await closedOnUiThread.Task.WaitAsync(TimeSpan.FromSeconds(10));
            closedOnUi.Should().BeTrue("the login job completes on a worker but the overlay belongs to Avalonia");
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => service.StopAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task CancelStopsTheLogin()
    {
        using var jobs = new JobMonitor(NullLogger<JobMonitor>.Instance);
        using var job = new LoginJob();
        var runningJob = jobs.Begin<LoginJob, bool>(job, async context =>
        {
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
            return true;
        });

        await Dispatcher.UIThread.InvokeAsync(() => new NexusLoginOverlayViewModel(runningJob.Job, jobs).Cancel.Execute(R3.Unit.Default));

        var act = async () => await runningJob.Job.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await act.Should().ThrowAsync<OperationCanceledException>();
        runningJob.Job.Status.Should().Be(JobStatus.Cancelled);
    }

    [Fact]
    public async Task EndOfAnEarlierLoginKeepsThePopupOfTheNewOne()
    {
        using var jobs = new JobMonitor(NullLogger<JobMonitor>.Instance);
        using var firstJob = new LoginJob();
        using var secondJob = new LoginJob();
        var controller = new OverlayController();
        var service = new NexusLoginOverlayService(controller, jobs);
        await service.StartAsync(CancellationToken.None);

        try
        {
            // Ends only when told to, some time after it was cancelled
            var endOfFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = jobs.Begin<LoginJob, bool>(firstJob, _ => new ValueTask<bool>(endOfFirst.Task));
            await WaitForPopupOf(first.Job.Id);
            var endOfSecond = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = jobs.Begin<LoginJob, bool>(secondJob, _ => new ValueTask<bool>(endOfSecond.Task));
            await WaitForPopupOf(second.Job.Id);

            endOfFirst.SetException(new OperationCanceledException());
            await first.Job.WaitAsync().ContinueWith(static _ => { });
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);

            controller.CurrentOverlay.Should().BeOfType<NexusLoginOverlayViewModel>().Which.JobId.Should().Be(second.Job.Id);
            endOfSecond.SetResult(true);
            await second;
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => service.StopAsync(CancellationToken.None));
        }

        async Task WaitForPopupOf(JobId jobId)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while ((controller.CurrentOverlay as NexusLoginOverlayViewModel)?.JobId != jobId) await Task.Delay(10, cts.Token);
        }
    }

    private sealed class LoginJob : IOAuthJob, IJobDefinition<bool>
    {
        public R3.BehaviorSubject<Uri?> LoginUriSubject { get; } = new(null);

        public void Dispose() => LoginUriSubject.Dispose();
    }
}
