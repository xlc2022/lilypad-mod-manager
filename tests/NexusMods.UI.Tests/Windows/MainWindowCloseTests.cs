using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.App.UI.Pages.MyGames;
using NexusMods.App.UI.Settings;
using NexusMods.App.UI.Windows;
using NexusMods.App.UI.WorkspaceSystem;
using NexusMods.Sdk.Settings;
using NexusMods.UI.Sdk;
using NexusMods.UI.Tests.Framework;
using NSubstitute;

namespace NexusMods.UI.Tests.Windows;

public class MainWindowCloseTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task ClosingTheApp_WaitsForPagesWithUnsavedEdits()
    {
        // the welcome message would stay open in the overlay controller that other tests use too
        Provider.GetRequiredService<ISettingsManager>().Update<WelcomeSettings>(settings => settings with { HasShownWelcomeMessage = true });

        await using var host = await App.GetMainWindow();
        var window = (MainWindow)typeof(WindowHost).GetField("_window", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host)!;

        var page = Substitute.For<IPageViewModelInterface>();
        page.Activator.Returns(new ReactiveUI.ViewModelActivator());

        await OnUi(() =>
        {
            Action? closeAfterConfirmation = null;
            page.CanClose(Arg.Do<Action>(close => closeAfterConfirmation = close)).Returns(false);

            // the page is in a workspace that isn't shown
            var controller = window.ViewModel!.WorkspaceController;
            var home = controller.ChangeOrCreateWorkspaceByContext<HomeContext>(() => new PageData { FactoryId = MyGamesPageFactory.StaticId, Context = new MyGamesPageContext() });
            controller.ChangeOrCreateWorkspaceByContext<DownloadsContext>(() => DynamicData.Kernel.Optional<PageData>.None);

            var tab = home.Panels[0].Tabs[0];
            var previousPage = tab.Contents;
            tab.Contents = new Page { ViewModel = page, PageData = previousPage.PageData };

            window.Close();
            window.IsVisible.Should().BeTrue("the user has to answer first");

            // the user agreed, so the window closes again and asks the pages that are left
            page.ClearReceivedCalls();
            closeAfterConfirmation!();
            page.ReceivedWithAnyArgs(1).CanClose(null!);
            window.IsVisible.Should().BeTrue();

            page.CanClose(null!).ReturnsForAnyArgs(true);
            window.ViewModel!.CanClose(() => { }).Should().BeTrue();

            tab.Contents = previousPage;
        });
    }
}
