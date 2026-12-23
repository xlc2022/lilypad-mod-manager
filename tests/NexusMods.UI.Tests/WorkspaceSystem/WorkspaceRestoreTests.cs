using System.Reflection;
using Avalonia;
using DynamicData.Kernel;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.App.UI.Controls.Navigation;
using NexusMods.App.UI.Pages;
using NexusMods.App.UI.Pages.Downloads;
using NexusMods.App.UI.Pages.MyGames;
using NexusMods.App.UI.Pages.Settings;
using NexusMods.App.UI.Settings;
using NexusMods.App.UI.Windows;
using NexusMods.App.UI.WorkspaceSystem;
using NexusMods.Sdk.Settings;
using NexusMods.UI.Tests.Framework;
using ReactiveUI;

namespace NexusMods.UI.Tests.WorkspaceSystem;

/// <summary>
/// Saves the workspaces of the real main window and restores them in a new one, like a restart of the app does.
/// </summary>
public class WorkspaceRestoreTests(IServiceProvider provider) : AUiTest(provider)
{
    private static PageData Games => new() { FactoryId = MyGamesPageFactory.StaticId, Context = new MyGamesPageContext() };
    private static PageData Settings => new() { FactoryId = SettingsPageFactory.StaticId, Context = new SettingsPageContext() };
    private static PageData Downloads => new() { FactoryId = DownloadsPageFactory.StaticId, Context = new DownloadsPageContext { GameScope = default } };

    private static MainWindowViewModel GetViewModel(WindowHost host) =>
        (MainWindowViewModel)typeof(WindowHost).GetField("_viewModel", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host)!;

    private static async Task Settle()
    {
        for (var i = 0; i < 6; i++)
        {
            await Task.Delay(300);
            await WindowHost.Flush();
        }
    }

    private static string[] GetTitles(IPanelViewModel panel) => panel.Tabs.Select(tab => tab.Header.Title).ToArray();

    private async Task<MainWindowViewModel> Restart(WindowHost host, MainWindowViewModel viewModel)
    {
        await OnUi(() => Provider.GetRequiredService<IWindowManager>().SaveWindowState(viewModel));
        await host.DisposeAsync();

        _host = await App.GetMainWindow();
        await Settle();
        return GetViewModel(_host);
    }

    private WindowHost _host = null!;

    [Fact]
    public async Task Restart_KeepsPanelsAndTabs()
    {
        // the welcome message would stay open in the overlay controller that other tests use too
        Provider.GetRequiredService<ISettingsManager>().Update<WelcomeSettings>(settings => settings with { HasShownWelcomeMessage = true });

        _host = await App.GetMainWindow();
        await Settle();
        var viewModel = GetViewModel(_host);

        // two panels, the left one with two tabs
        await OnUi(() =>
        {
            var controller = viewModel.WorkspaceController;
            var home = controller.ChangeOrCreateWorkspaceByContext<HomeContext>(() => Games);
            controller.OpenPage(home.Id, Games, new OpenPageBehavior.NewPanel(Optional<WorkspaceGridState>.None), checkOtherPanels: false);
        });
        await Settle();

        await OnUi(() =>
        {
            var home = viewModel.WorkspaceController.ActiveWorkspace;
            home.Panels.Should().HaveCount(2);
            home.Panels[0].LogicalBounds = new Rect(0, 0, 0.7, 1);
            home.Panels[1].LogicalBounds = new Rect(0.7, 0, 0.3, 1);
            home.Panels[0].AddCustomTab(Settings);
            home.Panels[0].SelectTab(home.Panels[0].Tabs[0].Id);
            home.Panels[0].IsSelected = true;
        });
        await Settle();

        var titles = GetTitles(viewModel.WorkspaceController.ActiveWorkspace.Panels[0]);
        viewModel = await Restart(_host, viewModel);

        await OnUi(() =>
        {
            var home = viewModel.WorkspaceController.ActiveWorkspace;
            home.Context.Should().BeOfType<HomeContext>();
            home.Panels.Select(panel => panel.LogicalBounds).Should().Equal(new Rect(0, 0, 0.7, 1), new Rect(0.7, 0, 0.3, 1));
            GetTitles(home.Panels[0]).Should().Equal(titles);
            home.Panels[0].SelectedTab.Should().BeSameAs(home.Panels[0].Tabs[0]);
            home.Panels[0].Tabs.Select(tab => tab.IsVisible).Should().Equal(true, false);
            home.SelectedPanel.Should().BeSameAs(home.Panels[0]);

            // a "New Tab" page isn't saved
            home.Panels[0].AddDefaultTab();
            viewModel.WorkspaceController.ChangeOrCreateWorkspaceByContext<DownloadsContext>(() => Downloads);
        });
        await Settle();

        viewModel = await Restart(_host, viewModel);

        // Home hasn't been shown since the start
        await OnUi(() =>
        {
            var controller = viewModel.WorkspaceController;
            controller.ActiveWorkspace.Context.Should().BeOfType<DownloadsContext>();

            var home = controller.FindWorkspacesByContext<HomeContext>().Single().Item1;
            home.Panels[0].SelectedTab.Should().BeSameAs(home.Panels[0].Tabs[^1]);
            home.Panels[0].SelectTab(home.Panels[0].Tabs[1].Id);
            home.Panels[0].AddCustomTab(Games);
            home.Panels[0].Tabs.Should().HaveCount(3);
            home.Panels[0].SelectTab(home.Panels[0].Tabs[2].Id);

            Exception? error = null;
            viewModel.TopBar.OpenSettingsCommand
                .Execute(NavigationInformation.From(NavigationInput.Default))
                .Subscribe(_ => { }, e => error = e);

            error.Should().BeNull();
            controller.ActiveWorkspace.Should().BeSameAs(home);

            // Settings replaces the selected tab, not the first one
            home.Panels[0].Tabs[0].Contents.PageData.Context.Should().BeOfType<MyGamesPageContext>();
            home.Panels[0].Tabs[2].Contents.PageData.Context.Should().BeOfType<SettingsPageContext>();
            home.Panels[0].SelectedTab.Should().BeSameAs(home.Panels[0].Tabs[2]);
        });
        await Settle();

        // the arrangement also survives being shown late
        await OnUi(() =>
        {
            var home = viewModel.WorkspaceController.ActiveWorkspace;
            home.Panels.Select(panel => panel.LogicalBounds).Should().Equal(new Rect(0, 0, 0.7, 1), new Rect(0.7, 0, 0.3, 1));
        });
        await _host.DisposeAsync();
    }
}
