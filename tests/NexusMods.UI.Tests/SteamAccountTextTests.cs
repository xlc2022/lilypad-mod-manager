using FluentAssertions;
using NexusMods.Abstractions.Steam;
using NexusMods.App.UI.Steam;

namespace NexusMods.UI.Tests;

public class SteamAccountTextTests
{
    private static SteamAccountState SignedIn(DateTimeOffset? expiresAt = null, bool needsSignIn = false)
    {
        return new SteamAccountState(IsSignedIn: true, AccountName: "lily", SteamId: 1, ExpiresAt: expiresAt, NeedsSignIn: needsSignIn);
    }

    [Fact]
    public void SignedOutState_IsSignedOut()
    {
        SteamAccountText.GetStatus(SteamAccountState.SignedOut).Should().Be(SteamAccountStatus.SignedOut);
    }

    [Fact]
    public void UsableSignIn_IsSignedIn()
    {
        SteamAccountText.GetStatus(SignedIn()).Should().Be(SteamAccountStatus.SignedIn);
        SteamAccountText.GetStatus(SignedIn(DateTimeOffset.UtcNow.AddDays(30))).Should().Be(SteamAccountStatus.SignedIn);
    }

    [Fact]
    public void RejectedOrExpiredSignIn_NeedsSignIn()
    {
        SteamAccountText.GetStatus(SignedIn(needsSignIn: true)).Should().Be(SteamAccountStatus.NeedsSignIn);
        SteamAccountText.GetStatus(SignedIn(DateTimeOffset.UtcNow.AddDays(-1))).Should().Be(SteamAccountStatus.NeedsSignIn);
        SteamAccountText.GetStatus(SteamAccountState.SignedOut with { NeedsSignIn = true }).Should().Be(SteamAccountStatus.NeedsSignIn, "Steam rejected the saved sign-in");
    }

    [Fact]
    public void ButtonLabel_ShowsTheStateWithoutTheTooltip()
    {
        SteamAccountText.ButtonLabel(SteamAccountStatus.SignedOut, null).Should().Be("Steam");
        SteamAccountText.ButtonLabel(SteamAccountStatus.SignedIn, "lily").Should().Be("lily");
        SteamAccountText.ButtonLabel(SteamAccountStatus.SignedIn, null).Should().Be("Signed in");
        SteamAccountText.ButtonLabel(SteamAccountStatus.NeedsSignIn, "lily").Should().Be("Sign in again");
    }

    [Fact]
    public void ButtonLabel_ShortensLongAccountNames()
    {
        var label = SteamAccountText.ButtonLabel(SteamAccountStatus.SignedIn, new string('a', 64));
        label.Should().HaveLength(24).And.EndWith("…");
    }

    [Fact]
    public void ToolTip_SaysWhoIsSignedInAndWhatTheSignInIsFor()
    {
        var toolTip = SteamAccountText.ToolTip(SteamAccountStatus.SignedIn, new string('a', 64));
        toolTip.Should().Contain(new string('a', 64)).And.Contain(SteamAccountText.Purpose);
    }

    [Fact]
    public void AboutMarkdown_ShowsTheExpiryOnlyWhileSignedIn()
    {
        var expiresAt = DateTimeOffset.UtcNow.AddDays(30);

        SteamAccountText.AboutMarkdown(SteamAccountStatus.SignedIn, SignedIn(expiresAt)).Should().Contain("lasts until");
        SteamAccountText.AboutMarkdown(SteamAccountStatus.SignedIn, SignedIn()).Should().NotContain("lasts until");
        SteamAccountText.AboutMarkdown(SteamAccountStatus.NeedsSignIn, SignedIn(expiresAt, needsSignIn: true)).Should().Contain("expired").And.NotContain("lasts until");
    }

    [Fact]
    public void SignInFailedMarkdown_IncludesTheReasonWhenThereIsOne()
    {
        SteamAccountText.SignInFailedMarkdown("Steam is down").Should().Contain("Steam is down");
        SteamAccountText.SignInFailedMarkdown(null).Should().Contain("app log");
    }
}
