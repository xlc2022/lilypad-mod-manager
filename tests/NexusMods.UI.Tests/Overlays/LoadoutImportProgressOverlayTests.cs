using FluentAssertions;
using NexusMods.App.UI.Pages.MyLoadouts.GameLoadoutsSectionEntry;

namespace NexusMods.UI.Tests.Overlays;

public class LoadoutImportProgressOverlayTests
{
    [Fact]
    public void DescriptionNamesTheLoadoutBeingImported()
    {
        var overlay = new LoadoutImportProgressOverlayViewModel("Night City playthrough");

        overlay.Description.Should().Contain("Night City playthrough");
    }

    [Fact]
    public void CancelRequestsCancellationOfTheImportToken()
    {
        var overlay = new LoadoutImportProgressOverlayViewModel("Night City");
        overlay.CancellationToken.IsCancellationRequested.Should().BeFalse();

        overlay.RequestCancel();

        overlay.CancellationToken.IsCancellationRequested.Should().BeTrue();
        overlay.IsCancelling.Should().BeTrue();
    }

    [Fact]
    public void CancelIsSafeToPressAgain()
    {
        var overlay = new LoadoutImportProgressOverlayViewModel("Night City");

        overlay.RequestCancel();
        overlay.RequestCancel();

        overlay.CancellationToken.IsCancellationRequested.Should().BeTrue();
        overlay.IsCancelling.Should().BeTrue();
    }
}