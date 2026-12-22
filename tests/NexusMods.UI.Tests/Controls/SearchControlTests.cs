using Avalonia.Controls;
using FluentAssertions;
using NexusMods.App.UI.Controls.Search;

namespace NexusMods.UI.Tests.Controls;

public class SearchControlTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task HidingTheSearchClearsIt()
    {
        await OnUi(() =>
        {
            var control = new SearchControl();
            control.ToggleSearchPanelVisibility();
            control.IsSearchVisible.Should().BeTrue();
            control.FindControl<TextBox>("SearchTextBox")!.Text = "armor";

            control.ToggleSearchPanelVisibility();

            control.IsSearchVisible.Should().BeFalse();
            control.SearchText.Should().BeEmpty("a search the user can't see must not hide rows");
        });
    }
}
