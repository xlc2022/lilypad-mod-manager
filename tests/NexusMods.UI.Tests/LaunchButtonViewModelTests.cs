using FluentAssertions;
using NexusMods.App.UI.LeftMenu.Items;
using NexusMods.App.UI.Resources;
using Xunit;

namespace NexusMods.UI.Tests;

public class LaunchButtonViewModelTests
{
    [Fact]
    public void EntryPointNotFound_gets_the_license_agreement_message()
    {
        var (title, description) = LaunchButtonViewModel.GetLaunchFailureMessage(-1073741511);

        title.Should().Be(Language.LaunchButtonViewModel_LaunchGame_Failed_Title);
        description.Should().Contain("license agreement");
    }

    [Fact]
    public void Other_exit_codes_get_the_generic_message()
    {
        var (title, description) = LaunchButtonViewModel.GetLaunchFailureMessage(1);

        title.Should().Be(Language.LaunchButtonViewModel_LaunchGame_Failed_Title);
        description.Should().Contain("1");
    }
}
