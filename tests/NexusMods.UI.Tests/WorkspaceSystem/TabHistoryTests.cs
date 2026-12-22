using System.Reactive.Linq;
using FluentAssertions;
using NexusMods.App.UI.WorkspaceSystem;

namespace NexusMods.UI.Tests.WorkspaceSystem;

public class TabHistoryTests : AUiTest
{
    private record NumberedPageContext(int Number) : IPageFactoryContext;

    private record EphemeralPageContext : IPageFactoryContext
    {
        public bool IsEphemeral => true;
    }

    private readonly List<int> _opened = [];
    private readonly TabHistory _history;

    public TabHistoryTests(IServiceProvider provider) : base(provider)
    {
        _history = new TabHistory(pageData =>
        {
            _opened.Add(((NumberedPageContext)pageData.Context).Number);
            _history!.AddToHistory(pageData);
        }, canClosePageFunc: _ => true);
    }

    private void Visit(int number) => Visit(new NumberedPageContext(number));
    private void Visit(IPageFactoryContext context) => _history.AddToHistory(new PageData { FactoryId = PageFactoryId.From(Guid.Empty), Context = context });

    private async Task GoBackUntilDisabled()
    {
        while (await _history.GoBackCommand.CanExecute.FirstAsync())
        {
            await _history.GoBackCommand.Execute();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(25)]
    public async Task GoingBack_EndsAtTheOldestRememberedPage(int numPages)
    {
        for (var i = 1; i <= numPages; i++) Visit(i);

        await GoBackUntilDisabled();

        var oldest = Math.Max(1, numPages - 9);
        _opened.Should().Equal(Enumerable.Range(oldest, numPages - oldest).Reverse());
    }

    [Fact]
    public async Task GoingBack_NeverOpensAnOverwrittenPageAfterTheHistoryWasCut()
    {
        for (var i = 1; i <= 13; i++) Visit(i);

        // pages 4 to 13 are remembered
        for (var i = 0; i < 6; i++) await _history.GoBackCommand.Execute();
        _opened.Should().EndWith(7);
        _opened.Clear();

        Visit(new EphemeralPageContext());
        await GoBackUntilDisabled();
        _opened.Should().Equal(7, 6, 5, 4);
    }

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
