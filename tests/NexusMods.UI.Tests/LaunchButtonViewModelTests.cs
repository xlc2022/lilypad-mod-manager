using FluentAssertions;
using NexusMods.App.UI.LeftMenu.Items;
using NexusMods.App.UI.Resources;
using Xunit;

namespace NexusMods.UI.Tests;

public class LaunchButtonViewModelTests
{
    [Fact]
    public void EntryPointNotFound_names_both_causes_for_any_store()
    {
        var (title, description) = LaunchButtonViewModel.GetLaunchFailureMessage(-1073741511);

        title.Should().Be(Language.LaunchButtonViewModel_LaunchGame_Failed_Title);
        // A fresh install that was never started from its store, or a mod DLL built for another game version.
        description.Should().Contain("license agreement");
        description.Should().Contain("DLL");
        // The launch button serves every game and store, so the message must not assume Steam.
        description.Should().Contain("store's launcher");
    }

    [Fact]
    public void Other_exit_codes_get_the_generic_message()
    {
        var (title, description) = LaunchButtonViewModel.GetLaunchFailureMessage(1);

        // A crash after hours of play ends here too, so the message must not say the game failed to start.
        title.Should().Be(Language.LaunchButtonViewModel_LaunchGame_ClosedWithError_Title);
        description.Should().NotContain("failed to start");
        description.Should().Contain("1");
    }
}
