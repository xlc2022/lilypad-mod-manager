using Avalonia.Controls;
using Avalonia.Threading;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.App.UI.Pages.Sorting;
using NexusMods.App.UI.Windows;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Sdk.Games;
using NexusMods.UI.Tests.Framework;

namespace NexusMods.UI.Tests.Pages;

public class FileConflictsViewTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task TheHelpButtonShowsAndHidesTheHelp()
    {
        var loadout = await TestLoadouts.Create(Connection, Provider.GetRequiredService<Cyberpunk2077Game>(), GameStore.Unknown);

        await OnUi(() =>
        {
            var viewModel = new FileConflictsViewModel(Provider, Provider.GetRequiredService<IWindowManager>(), loadout);
            var view = new FileConflictsView { ViewModel = viewModel };
            var window = new Window { Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var wasDismissed = viewModel.AlertSettingsWrapper.IsDismissed;
                view.FindControl<Control>("FileConflictsAlert")!.IsVisible.Should().Be(!wasDismissed);

                view.FindControl<Button>("InfoAlertButton")!.Command!.Execute(null);
                Dispatcher.UIThread.RunJobs();
                view.FindControl<Control>("FileConflictsAlert")!.IsVisible.Should().Be(wasDismissed);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
