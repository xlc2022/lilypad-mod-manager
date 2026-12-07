using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using FluentAssertions;
using NexusMods.Abstractions.Steam;
using NexusMods.App.UI.Controls;
using NexusMods.App.UI.Controls.TopBar;
using NexusMods.App.UI.Steam;

namespace NexusMods.UI.Tests.Controls;

public class TopBarSteamAccountTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task SteamButton_FollowsTheSignInState()
    {
        await using var host = await App.GetControl<TopBarView, TopBarDesignViewModel, ITopBarViewModel>();

        // signed out
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var (button, signIn, signOut) = GetControls(host.View);
            button.IsVisible.Should().BeTrue();
            button.Text.Should().Be("Steam");
            AutomationProperties.GetName(button).Should().Contain("not signed in");
            ToolTip.GetTip(button).Should().BeOfType<string>().Which.Should().Contain(SteamAccountText.Purpose);
            signIn.IsVisible.Should().BeTrue();
            signIn.Header.Should().Be("Sign in to Steam");
            signOut.IsVisible.Should().BeFalse();
        });

        // signed in
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            host.ViewModel.SteamSignInCommand.Execute(R3.Unit.Default);

            var (button, signIn, signOut) = GetControls(host.View);
            button.Text.Should().Be("lilypad_player");
            button.ShowIcon.Should().Be(StandardButton.ShowIconOptions.Left);
            AutomationProperties.GetName(button).Should().Contain("signed in to Steam as lilypad_player");
            signIn.IsVisible.Should().BeFalse();
            signOut.IsVisible.Should().BeTrue();
            signOut.Header.Should().Be("Sign out of Steam");
        });

        // Steam rejected the saved sign-in
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            host.ViewModel.SteamAccount = host.ViewModel.SteamAccount with { NeedsSignIn = true };
            host.ViewModel.SteamStatus = SteamAccountText.GetStatus(host.ViewModel.SteamAccount);

            var (button, signIn, signOut) = GetControls(host.View);
            button.Text.Should().Be("Sign in again");
            button.ShowIcon.Should().Be(StandardButton.ShowIconOptions.Both);
            AutomationProperties.GetName(button).Should().Contain("expired");
            signIn.IsVisible.Should().BeTrue();
            signIn.Header.Should().Be("Sign in to Steam again");
            signOut.IsVisible.Should().BeTrue();
        });
    }

    private static (StandardButton Button, MenuItem SignIn, MenuItem SignOut) GetControls(TopBarView view)
    {
        var button = view.FindControl<StandardButton>("SteamAccountButton")!;
        var items = ((MenuFlyout)button.Flyout!).Items.OfType<MenuItem>().ToArray();
        return (button, items.Single(item => item.Name == "SteamSignInMenuItem"), items.Single(item => item.Name == "SteamSignOutMenuItem"));
    }
}
