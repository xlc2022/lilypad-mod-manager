using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using FluentAssertions;
using NexusMods.Abstractions.GOG;
using NexusMods.App.UI.Controls;
using NexusMods.App.UI.Controls.TopBar;
using NexusMods.App.UI.Gog;

namespace NexusMods.UI.Tests.Controls;

public class TopBarGogAccountTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task GogButton_FollowsTheSignInState()
    {
        await using var host = await App.GetControl<TopBarView, TopBarDesignViewModel, ITopBarViewModel>();

        // signed out
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var (button, signIn, signOut) = GetControls(host.View);
            button.IsVisible.Should().BeTrue();
            button.Text.Should().Be("GOG");
            AutomationProperties.GetName(button).Should().Contain("not signed in");
            ToolTip.GetTip(button).Should().BeOfType<string>().Which.Should().Contain(GogAccountText.Purpose);
            signIn.IsVisible.Should().BeTrue();
            signIn.Header.Should().Be("Sign in to GOG");
            signOut.IsVisible.Should().BeFalse();
        });

        // signed in
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            host.ViewModel.GogSignInCommand.Execute(R3.Unit.Default);

            var (button, signIn, signOut) = GetControls(host.View);
            button.Text.Should().Be("lilypad_player");
            button.ShowIcon.Should().Be(StandardButton.ShowIconOptions.Left);
            AutomationProperties.GetName(button).Should().Contain("signed in to GOG as lilypad_player");
            signIn.IsVisible.Should().BeFalse();
            signOut.IsVisible.Should().BeTrue();
            signOut.Header.Should().Be("Sign out of GOG");
        });

        // GOG rejected the saved sign-in
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            host.ViewModel.GogAccount = host.ViewModel.GogAccount with { NeedsSignIn = true };
            host.ViewModel.GogStatus = GogAccountText.GetStatus(host.ViewModel.GogAccount);

            var (button, signIn, signOut) = GetControls(host.View);
            button.Text.Should().Be("Sign in again");
            button.ShowIcon.Should().Be(StandardButton.ShowIconOptions.Both);
            AutomationProperties.GetName(button).Should().Contain("no longer accepts");
            signIn.IsVisible.Should().BeTrue();
            signIn.Header.Should().Be("Sign in to GOG again");
            signOut.IsVisible.Should().BeTrue();
        });
    }

    private static (StandardButton Button, MenuItem SignIn, MenuItem SignOut) GetControls(TopBarView view)
    {
        var button = view.FindControl<StandardButton>("GogAccountButton")!;
        var items = ((MenuFlyout)button.Flyout!).Items.OfType<MenuItem>().ToArray();
        return (button, items.Single(item => item.Name == "GogSignInMenuItem"), items.Single(item => item.Name == "GogSignOutMenuItem"));
    }
}
