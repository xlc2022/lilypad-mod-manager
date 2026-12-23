using Avalonia.Controls;
using FluentAssertions;
using NexusMods.App.UI.Controls.Alerts;
using NexusMods.UI.Tests.Framework;

namespace NexusMods.UI.Tests.Controls;

public class AlertTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task Alert_FollowsItsSettingsAfterItsTabWasLeft()
    {
        var settings = new AlertSettingsWrapper();
        Alert alert = null!;
        TabControl tabs = null!;
        Window window = null!;

        await OnUi(() =>
        {
            alert = new Alert { AlertSettings = settings };
            tabs = new TabControl
            {
                ItemsSource = new[] { new TabItem { Content = alert }, new TabItem { Content = new TextBlock() } },
            };
            window = new Window { Content = tabs };
            window.Show();
        });
        await WaitUntilLoaded(alert, isLoaded: true);

        await OnUi(() => tabs.SelectedIndex = 1);
        await WaitUntilLoaded(alert, isLoaded: false);

        await OnUi(() => tabs.SelectedIndex = 0);
        await WaitUntilLoaded(alert, isLoaded: true);

        await OnUi(() =>
        {
            settings.ToggleAlert();
            alert.IsDismissed.Should().BeTrue();
            alert.IsVisible.Should().BeFalse();

            settings.ToggleAlert();
            alert.IsDismissed.Should().BeFalse();
            alert.IsVisible.Should().BeTrue();

            window.Hide();
        });
    }

    private async Task WaitUntilLoaded(Alert alert, bool isLoaded)
    {
        await EventuallyOnUi(() =>
        {
            alert.IsLoaded.Should().Be(isLoaded);
        });
        await WindowHost.Flush();
    }
}
