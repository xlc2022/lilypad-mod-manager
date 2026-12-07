using FluentAssertions;
using NexusMods.Abstractions.GOG;
using NexusMods.App.UI.Gog;
using NexusMods.App.UI.Steam;

namespace NexusMods.UI.Tests;

public class GogAccountTextTests
{
    private static GogAccountState SignedIn(bool needsSignIn = false)
    {
        return new GogAccountState(IsSignedIn: true, UserName: "lily", UserId: 1, NeedsSignIn: needsSignIn);
    }

    [Fact]
    public void SignedOutState_IsSignedOut()
    {
        GogAccountText.GetStatus(GogAccountState.SignedOut).Should().Be(GogAccountStatus.SignedOut);
    }

    [Fact]
    public void SavedSignIn_IsSignedIn()
    {
        GogAccountText.GetStatus(SignedIn()).Should().Be(GogAccountStatus.SignedIn);
    }

    [Fact]
    public void RejectedSignIn_NeedsSignIn()
    {
        GogAccountText.GetStatus(SignedIn(needsSignIn: true)).Should().Be(GogAccountStatus.NeedsSignIn);
        GogAccountText.GetStatus(GogAccountState.SignedOut with { NeedsSignIn = true }).Should().Be(GogAccountStatus.NeedsSignIn, "GOG rejected the saved sign-in and the app forgot it");
    }

    [Fact]
    public void ButtonLabel_ShowsTheStateWithoutTheTooltip()
    {
        GogAccountText.ButtonLabel(GogAccountStatus.SignedOut, null).Should().Be("GOG");
        GogAccountText.ButtonLabel(GogAccountStatus.SignedIn, "lily").Should().Be("lily");
        GogAccountText.ButtonLabel(GogAccountStatus.SignedIn, null).Should().Be("Signed in");
        GogAccountText.ButtonLabel(GogAccountStatus.NeedsSignIn, "lily").Should().Be("Sign in again");
    }

    [Fact]
    public void ButtonLabel_ShortensLongUserNamesLikeTheSteamButton()
    {
        var name = new string('a', 64);
        var label = GogAccountText.ButtonLabel(GogAccountStatus.SignedIn, name);
        label.Should().HaveLength(24).And.EndWith("…");
        label.Should().Be(SteamAccountText.ButtonLabel(SteamAccountStatus.SignedIn, name));
    }

    [Fact]
    public void ToolTip_SaysWhoIsSignedInAndWhatTheSignInIsFor()
    {
        var toolTip = GogAccountText.ToolTip(GogAccountStatus.SignedIn, new string('a', 64));
        toolTip.Should().Contain(new string('a', 64)).And.Contain(GogAccountText.Purpose);
    }

    [Fact]
    public void Purpose_SaysTheSignInIsOptional()
    {
        // GOG lists the files of most games to anyone
        GogAccountText.Purpose.Should().Contain("optional").And.Contain("without it");
        GogAccountText.AboutMarkdown(GogAccountStatus.SignedOut, GogAccountState.SignedOut).Should().Contain("not signed in").And.Contain(GogAccountText.Purpose);
        GogAccountText.SignInToListFilesMarkdown("Cyberpunk 2077").Should().Contain("Cyberpunk 2077").And.Contain("Most GOG games don’t need this");
    }

    [Fact]
    public void WaitingAndTimedOutText_NameTheTimeTheAppWaits()
    {
        var minutes = $"{GogSignInFlow.DefaultTimeout.TotalMinutes:0} minutes";
        GogAccountText.WaitingBody.Should().Contain(minutes);
        GogAccountText.TimedOutBody.Should().Contain(minutes);
    }

    [Fact]
    public void SignInFailedMarkdown_IncludesTheReasonWhenThereIsOne()
    {
        GogAccountText.SignInFailedMarkdown("GOG is down").Should().Contain("GOG is down");
        GogAccountText.SignInFailedMarkdown(null).Should().Contain("app log");
    }
}
