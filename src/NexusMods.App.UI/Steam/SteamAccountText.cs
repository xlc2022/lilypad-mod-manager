using NexusMods.Abstractions.Steam;

namespace NexusMods.App.UI.Steam;

/// <summary>
/// What the app shows about the Steam sign-in.
/// </summary>
public enum SteamAccountStatus
{
    /// <summary>
    /// No sign-in is saved.
    /// </summary>
    SignedOut,

    /// <summary>
    /// Signed in, and the sign-in works.
    /// </summary>
    SignedIn,

    /// <summary>
    /// A sign-in is saved, but it expired or Steam rejected it.
    /// </summary>
    NeedsSignIn,
}

/// <summary>
/// User-facing text about the Steam sign-in, kept in one place so the top bar, the QR code window and the dialogs
/// use the same words.
/// </summary>
public static class SteamAccountText
{
    public const string ButtonLabelSignedOut = "Steam";
    public const string ButtonLabelSignedInWithoutName = "Signed in";
    public const string ButtonLabelNeedsSignIn = "Sign in again";

    public const string AutomationName = "Steam account";

    public const string SignIn = "Sign in to Steam";
    public const string SignInAgain = "Sign in to Steam again";
    public const string SignOut = "Sign out of Steam";
    public const string About = "What is the Steam sign-in for?";

    public const string Purpose =
        "Lilypad asks Steam for the list of files in your installed version of each Steam game, so it can tell original game files from mods. " +
        "It never downloads or changes anything in your Steam library.";

    public const string SharedByAllGames = "One sign-in covers all your Steam games.";

    public const string AboutTitle = "About the Steam sign-in";

    public const string QrWindowTitle = SignIn;
    public const string QrHeading = "Scan this code with the Steam mobile app";
    public const string QrImageName = "QR code for signing in to Steam";
    public const string QrCancelHint = "This window closes by itself once you approve the sign-in in the Steam mobile app.";
    public const string QrCancel = "Cancel sign-in";

    public const string SignOutTitle = "Sign out of Steam?";
    public const string SignOutBody =
        "Lilypad will forget the Steam sign-in saved on this computer. Your games, mods and Steam library stay as they are.\n\n" +
        "To check game files with Steam after that, you’ll need to sign in again with the Steam mobile app.";
    public const string SignOutConfirm = "Sign out";
    public const string SignOutCancel = "Stay signed in";

    public const string SignedOutToast = "Signed out of Steam";
    public const string SignOutFailedToast = "Couldn’t sign out of Steam. Try again.";

    public const string SignInFailedTitle = "Couldn’t sign in to Steam";
    public const string TryAgain = "Try again";
    public const string Close = "Close";

    /// <summary>
    /// Works out what to show for <paramref name="state"/>.
    /// </summary>
    public static SteamAccountStatus GetStatus(SteamAccountState state)
    {
        if (!state.IsSignedIn && !state.NeedsSignIn) return SteamAccountStatus.SignedOut;
        return state.IsUsable ? SteamAccountStatus.SignedIn : SteamAccountStatus.NeedsSignIn;
    }

    /// <summary>
    /// The text on the top bar button.
    /// </summary>
    public static string ButtonLabel(SteamAccountStatus status, string? accountName) => status switch
    {
        SteamAccountStatus.SignedIn => string.IsNullOrWhiteSpace(accountName) ? ButtonLabelSignedInWithoutName : Shorten(accountName),
        SteamAccountStatus.NeedsSignIn => ButtonLabelNeedsSignIn,
        _ => ButtonLabelSignedOut,
    };

    // A long account name must not push the other top bar buttons away. The tooltip and the dialog show it in full.
    private const int MaxButtonLabelLength = 24;

    private static string Shorten(string accountName)
    {
        return accountName.Length <= MaxButtonLabelLength ? accountName : accountName[..(MaxButtonLabelLength - 1)] + "…";
    }

    /// <summary>
    /// One sentence that says whether the user is signed in. Also the name screen readers announce for the top bar button.
    /// </summary>
    public static string StatusSentence(SteamAccountStatus status, string? accountName) => status switch
    {
        SteamAccountStatus.SignedIn => string.IsNullOrWhiteSpace(accountName)
            ? "You’re signed in to Steam."
            : $"You’re signed in to Steam as {accountName}.",
        SteamAccountStatus.NeedsSignIn => "Your Steam sign-in has expired. Sign in again so Lilypad can keep checking game files with Steam.",
        _ => "You’re not signed in to Steam.",
    };

    /// <summary>
    /// The tooltip of the top bar button: the status, then what the sign-in is for.
    /// </summary>
    public static string ToolTip(SteamAccountStatus status, string? accountName)
    {
        return $"{StatusSentence(status, accountName)}\n\n{Purpose}";
    }

    /// <summary>
    /// Markdown for the dialog that explains the sign-in.
    /// </summary>
    public static string AboutMarkdown(SteamAccountStatus status, SteamAccountState state)
    {
        var statusLine = StatusSentence(status, state.AccountName);
        if (status == SteamAccountStatus.SignedIn && state.ExpiresAt is { } expiresAt)
            statusLine += $" The sign-in lasts until {expiresAt.ToLocalTime():d}.";

        return $"""
            {statusLine}

            {Purpose}

            {SharedByAllGames} You sign in by scanning a QR code with the Steam mobile app, so Lilypad never sees your password. The sign-in is saved on this computer only and isn’t included in exported setups.
            """;
    }

    /// <summary>
    /// Toast after a sign-in.
    /// </summary>
    public static string SignedInToast(string? accountName)
    {
        return string.IsNullOrWhiteSpace(accountName) ? "Signed in to Steam" : $"Signed in to Steam as {accountName}";
    }

    /// <summary>
    /// Markdown for the dialog shown when a sign-in fails. <paramref name="reason"/> is what Steam reported, if anything.
    /// </summary>
    public static string SignInFailedMarkdown(string? reason)
    {
        var whatHappened = string.IsNullOrWhiteSpace(reason)
            ? "Something unexpected went wrong while signing in. The app log has the details."
            : $"Steam didn’t complete the sign-in: {reason}";

        return $"""
            {whatHappened}

            Nothing was changed. Check your internet connection and try again.
            """;
    }
}
