using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.ReactiveUI;
using DynamicData;
using JetBrains.Annotations;
using Microsoft.Extensions.Hosting;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Sdk.Jobs;

namespace NexusMods.App.UI.Overlays.Login;

[UsedImplicitly]
public class NexusLoginOverlayService : IHostedService
{
    private readonly IOverlayController _overlayController;
    private readonly IJobMonitor _jobMonitor;
    private readonly CompositeDisposable _compositeDisposable;

    private NexusLoginOverlayViewModel? _overlayViewModel;

    public NexusLoginOverlayService(IOverlayController overlayController, IJobMonitor jobMonitor)
    {
        _overlayController = overlayController;
        _jobMonitor = jobMonitor;
        _compositeDisposable = new CompositeDisposable();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _jobMonitor
            .ObserveActiveJobs<IOAuthJob>()
            // The host starts before Avalonia sets RxApp.MainThreadScheduler.
            .ObserveOn(AvaloniaScheduler.Instance)
            .SubscribeWithErrorLogging(changeSet =>
            {
                if (changeSet.Any(x => x.Reason == ChangeReason.Remove && x.Current.Id == _overlayViewModel?.JobId))
                {
                    _overlayViewModel?.Close();
                    _overlayViewModel = null;
                }

                if (changeSet.Adds > 0)
                {
                    if (_overlayViewModel is not null)
                    {
                        // Only one login at a time
                        _jobMonitor.Cancel(_overlayViewModel.JobId);
                        _overlayViewModel.Close();
                    }

                    var job = changeSet.First(x => x.Reason == ChangeReason.Add).Current;
                    _overlayViewModel = new NexusLoginOverlayViewModel(job, _jobMonitor);

                    _overlayController.Enqueue(_overlayViewModel);
                }
            })
            .DisposeWith(_compositeDisposable);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _overlayViewModel?.Close();

        _compositeDisposable.Dispose();
        return Task.CompletedTask;
    }
}
