using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using FluentAssertions;
using NexusMods.App.UI.Controls.Navigation;
using NexusMods.App.UI.WorkspaceSystem;
using ReactiveUI;

namespace NexusMods.UI.Tests.Controls;

public class NavigationControlTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task EnterKey_NavigatesLikeANormalClick()
    {
        await OnUi(() =>
        {
            var received = new List<NavigationInformation>();
            var control = new NavigationControl
            {
                NavigationCommand = ReactiveCommand.Create<NavigationInformation>(received.Add),
            };
            var window = new Window { Content = control };
            window.Show();

            PressEnter(control);

            var openInNewTab = control.ContextMenu!.Items.OfType<MenuItem>().First();
            openInNewTab.Command!.Execute(openInNewTab.CommandParameter);

            // the choice from the context menu was for that click only
            PressEnter(control);

            window.Hide();

            var normalClick = NavigationInformation.From(NavigationInput.Default);
            received.Should().Equal(normalClick, NavigationInformation.From(OpenPageBehaviorType.NewTab), normalClick);
        });
    }

    private static void PressEnter(Control control)
    {
        control.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = control });
        control.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.Enter, Source = control });
    }
}
