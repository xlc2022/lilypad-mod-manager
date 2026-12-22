using FluentAssertions;
using NexusMods.App.UI.WorkspaceSystem;

namespace NexusMods.UI.Tests.WorkspaceSystem;

public class TabHistoryTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task GoingBackWaitsUntilThePageCanBeClosed()
    {
        await OnUi(() =>
        {
            var first = CreatePageData();
            var second = CreatePageData();

            List<PageData> opened = [];
            Action? continueAfterConfirmation = null;
            var hasUnsavedEdits = true;

            var history = new TabHistory(opened.Add, close =>
            {
                continueAfterConfirmation = close;
                return !hasUnsavedEdits;
            });
            history.AddToHistory(first);
            history.AddToHistory(second);

            history.GoBackCommand.Execute().Subscribe();
            opened.Should().BeEmpty();

            // The user cancelled: the page is still the current one, so going back still leads to the first
            history.GoBackCommand.Execute().Subscribe();
            opened.Should().BeEmpty();

            hasUnsavedEdits = false;
            continueAfterConfirmation!();
            opened.Should().ContainSingle().Which.Should().BeSameAs(first);
        });
    }

    private static PageData CreatePageData() => new()
    {
        FactoryId = PageFactoryId.From(Guid.NewGuid()),
        Context = new TestContext(),
    };

    private record TestContext : IPageFactoryContext;
}
