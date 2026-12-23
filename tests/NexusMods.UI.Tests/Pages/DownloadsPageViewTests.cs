using Avalonia.Controls;
using Avalonia.Threading;
using DynamicData;
using FluentAssertions;
using NexusMods.Abstractions.Downloads;
using NexusMods.App.UI.Controls;
using NexusMods.App.UI.Pages.Downloads;
using NSubstitute;
using R3;

namespace NexusMods.UI.Tests.Pages;

public class DownloadsPageViewTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task OnlyShowsTheButtonsThatDoSomethingForTheSelection()
    {
        await OnUi(() =>
        {
            var dataProvider = Substitute.For<IDownloadsDataProvider>();
            dataProvider.ObserveDownloads(Arg.Any<DownloadsFilter>()).Returns(System.Reactive.Linq.Observable.Never<IChangeSet<CompositeItemModel<DownloadId>, DownloadId>>());

            var hasRunning = new BehaviorSubject<bool>(false);
            var hasPaused = new BehaviorSubject<bool>(false);
            var hasActive = new BehaviorSubject<bool>(false);

            var viewModel = Substitute.For<IDownloadsPageViewModel>();
            viewModel.Activator.Returns(new ReactiveUI.ViewModelActivator());
            viewModel.Adapter.Returns(new DownloadsTreeDataGridAdapter(Provider, dataProvider, DownloadsFilter.All()));
            viewModel.SelectionHasRunningItems.Returns(hasRunning);
            viewModel.SelectionHasPausedItems.Returns(hasPaused);
            viewModel.SelectionHasActiveItems.Returns(hasActive);
            viewModel.PauseAllCommand.Returns(new ReactiveCommand<Unit>());
            viewModel.ResumeAllCommand.Returns(new ReactiveCommand<Unit>());
            viewModel.PauseSelectedCommand.Returns(new ReactiveCommand<Unit>());
            viewModel.ResumeSelectedCommand.Returns(new ReactiveCommand<Unit>());
            viewModel.CancelSelectedCommand.Returns(new ReactiveCommand<Unit>());

            var view = new DownloadsPageView { ViewModel = viewModel };
            var window = new Window { Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                VisibleButtons().Should().BeEmpty("nothing is selected");

                hasRunning.OnNext(true);
                hasActive.OnNext(true);
                Dispatcher.UIThread.RunJobs();
                VisibleButtons().Should().Equal("PauseSelectedButton", "CancelSelectedButton");

                hasRunning.OnNext(false);
                hasPaused.OnNext(true);
                Dispatcher.UIThread.RunJobs();
                VisibleButtons().Should().Equal("ResumeSelectedButton", "CancelSelectedButton");
            }
            finally
            {
                window.Close();
            }

            string[] VisibleButtons() => new[] { "PauseSelectedButton", "ResumeSelectedButton", "CancelSelectedButton" }
                .Where(name => view.FindControl<Button>(name)!.IsVisible)
                .ToArray();
        });
    }
}
