using FluentAssertions;
using NexusMods.Abstractions.Library;
using NexusMods.App.UI.Overlays;
using NexusMods.App.UI.Pages.Library;
using NexusMods.Sdk.Library;
using NSubstitute;

namespace NexusMods.UI.Tests.Pages;

public class LibraryItemRemoverTests(IServiceProvider provider) : AUiTest(provider)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyReportsARemovalThatTheUserConfirmed(bool isConfirmed)
    {
        var overlayController = Substitute.For<IOverlayController>();
        overlayController.EnqueueAndWait(Arg.Any<IOverlayViewModel<bool>>()).Returns(Task.FromResult(isConfirmed));
        var libraryService = Substitute.For<ILibraryService>();

        var isRemoved = await LibraryItemRemover.RemoveAsync(Connection, overlayController, libraryService, []);

        isRemoved.Should().Be(isConfirmed);
        await libraryService.Received(isConfirmed ? 1 : 0).RemoveLibraryItems(Arg.Any<IEnumerable<LibraryItem.ReadOnly>>());
    }
}
