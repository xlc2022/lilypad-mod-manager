using Avalonia.Controls;
using Avalonia.Threading;
using FluentAssertions;
using NexusMods.Abstractions.Diagnostics;
using NexusMods.App.UI.Pages.Diagnostics;
using NSubstitute;

namespace NexusMods.UI.Tests.Pages;

public class DiagnosticListViewTests(IServiceProvider provider) : AUiTest(provider)
{
    [Theory]
    [InlineData(LoadoutDiagnosticsState.Checking, 0, "CheckingBorder")]
    [InlineData(LoadoutDiagnosticsState.Checking, 1, null)]
    [InlineData(LoadoutDiagnosticsState.Failed, 0, "FailedBorder")]
    [InlineData(LoadoutDiagnosticsState.Failed, 1, "FailedBorder")]
    [InlineData(LoadoutDiagnosticsState.Completed, 0, "PassedBorder")]
    public async Task OnlyACompletedCheckWithoutProblemsSaysThatAllIsWell(LoadoutDiagnosticsState state, int numWarnings, string? visibleBorder)
    {
        await OnUi(() =>
        {
            var viewModel = Substitute.For<IDiagnosticListViewModel>();
            viewModel.Activator.Returns(new ReactiveUI.ViewModelActivator());
            viewModel.State.Returns(state);
            viewModel.NumWarnings.Returns(numWarnings);

            var view = new DiagnosticListView { ViewModel = viewModel };
            var window = new Window { Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                new[] { "PassedBorder", "CheckingBorder", "FailedBorder" }
                    .Where(name => view.FindControl<Border>(name)!.IsVisible)
                    .Should().Equal(visibleBorder is null ? [] : new[] { visibleBorder });
            }
            finally
            {
                window.Close();
            }
        });
    }
}
