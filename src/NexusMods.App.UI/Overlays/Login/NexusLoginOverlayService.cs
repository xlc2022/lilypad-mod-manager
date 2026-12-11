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
                if (changeSet.Removes > 0) _overlayViewModel?.Close();

                if (changeSet.Adds > 0)
                {
                    if (_overlayViewModel is not null)
                    {
                        _overlayViewModel.Close();
                        _overlayViewModel = null;
                    }

                    var job = changeSet.First(x => x.Reason == ChangeReason.Add).Current;
                    _overlayViewModel = new NexusLoginOverlayViewModel(job);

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
