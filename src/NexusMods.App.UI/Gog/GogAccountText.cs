using NexusMods.Abstractions.GOG;

namespace NexusMods.App.UI.Gog;

/// <summary>
/// What the app shows about the GOG sign-in.
/// </summary>
public enum GogAccountStatus
{
    /// <summary>
    /// No sign-in is saved.
    /// </summary>
    SignedOut,

    /// <summary>
    /// Signed in.
    /// </summary>
    SignedIn,

    /// <summary>
    /// GOG refused the saved sign-in.
    /// </summary>
    NeedsSignIn,
}

/// <summary>
/// User-facing text about the GOG sign-in, kept in one place so the top bar, My Games and the dialogs use the
/// same words.
/// </summary>
/// <remarks>
/// GOG lists the files of most games to anyone, so nothing here may say that checking game files needs a sign-in.
/// </remarks>
public static class GogAccountText
{
    public const string ButtonLabelSignedOut = "GOG";

    public const string AutomationName = "GOG account";

    public const string SignIn = "Sign in to GOG";
    public const string SignInAgain = "Sign in to GOG again";
    public const string SignOut = "Sign out of GOG";
    public const string About = "What is the GOG sign-in for?";

    public const string Purpose =
        "Signing in to GOG is optional. Lilypad can check the files of most GOG games without it. " +
        "Sign in if GOG asks for an account before it lists the files in your version of a game. " +
        "Lilypad never changes anything in your GOG library.";

    public const string SharedByAllGames = "One sign-in covers all your GOG games.";

    public const string AboutTitle = "About the GOG sign-in";

    public const string WaitingTitle = SignIn;
    public const string WaitingHeading = "Finish signing in to GOG in your browser";
    public const string WaitingBody =
        "GOG’s sign-in page has opened in your browser. This window closes by itself once you’ve signed in there.\n\n" +
        "If you don’t finish within 10 minutes, the sign-in is cancelled.";
    public const string WaitingCancel = "Cancel sign-in";

    public const string TimedOutTitle = "The GOG sign-in took too long";
    public const string TimedOutBody =
        "Lilypad waited 10 minutes for you to sign in on GOG’s page in your browser, then stopped waiting. Nothing was changed.\n\n" +
        "To sign in, try again and finish on GOG’s page.";

    public const string SignOutTitle = "Sign out of GOG?";
    public const string SignOutBody =
        "Lilypad will forget the GOG sign-in saved on this computer. Your games, mods and GOG library stay as they are.\n\n" +
        "Lilypad can still check the files of most GOG games. If GOG asks for an account again, you’ll sign in on GOG’s website in your browser.";
    public const string SignOutConfirm = "Sign out";
    public const string SignOutCancel = "Stay signed in";

    public const string SignedOutToast = "Signed out of GOG";
    public const string SignOutFailedToast = "Couldn’t sign out of GOG. Try again.";

    public const string SignInFailedTitle = "Couldn’t sign in to GOG";
    public const string TryAgain = "Try again";
    public const string Close = "Close";

    public const string NotNow = "Not now";

    /// <summary>
    /// Works out what to show for <paramref name="state"/>.
    /// </summary>
    public static GogAccountStatus GetStatus(GogAccountState state)
    {
        if (state.NeedsSignIn) return GogAccountStatus.NeedsSignIn;
        return state.IsSignedIn ? GogAccountStatus.SignedIn : GogAccountStatus.SignedOut;
    }

    /// <summary>
    /// The text on the top bar button.
    /// </summary>
    public static string ButtonLabel(GogAccountStatus status, string? userName) => status switch
    {
        GogAccountStatus.SignedIn => string.IsNullOrWhiteSpace(userName) ? StoreAccountLabel.SignedInWithoutName : StoreAccountLabel.Shorten(userName),
        GogAccountStatus.NeedsSignIn => StoreAccountLabel.NeedsSignIn,
        _ => ButtonLabelSignedOut,
    };

    /// <summary>
    /// One sentence that says whether the user is signed in. Also the name screen readers announce for the top bar button.
    /// </summary>
    public static string StatusSentence(GogAccountStatus status, string? userName) => status switch
    {
        GogAccountStatus.SignedIn => string.IsNullOrWhiteSpace(userName)
            ? "You’re signed in to GOG."
            : $"You’re signed in to GOG as {userName}.",
        GogAccountStatus.NeedsSignIn => "GOG no longer accepts your saved sign-in. Sign in again to keep using your GOG account in Lilypad.",
        _ => "You’re not signed in to GOG.",
    };

    /// <summary>
    /// The tooltip of the top bar button: the status, then what the sign-in is for.
    /// </summary>
    public static string ToolTip(GogAccountStatus status, string? userName)
    {
        return $"{StatusSentence(status, userName)}\n\n{Purpose}";
    }

    /// <summary>
    /// Markdown for the dialog that explains the sign-in.
    /// </summary>
    public static string AboutMarkdown(GogAccountStatus status, GogAccountState state)
    {
        return $"""
            {StatusSentence(status, state.UserName)}

            {Purpose}

            {SharedByAllGames} You sign in on GOG’s website in your browser, so Lilypad never sees your password. The sign-in is saved on this computer only and isn’t included in exported setups.
            """;
    }

    /// <summary>
    /// Toast after a sign-in.
    /// </summary>
    public static string SignedInToast(string? userName)
    {
        return string.IsNullOrWhiteSpace(userName) ? "Signed in to GOG" : $"Signed in to GOG as {userName}";
    }

    /// <summary>
    /// Markdown for the dialog shown when a sign-in fails. <paramref name="reason"/> is what GOG reported, if anything.
    /// </summary>
    public static string SignInFailedMarkdown(string? reason)
    {
        var whatHappened = string.IsNullOrWhiteSpace(reason)
            ? "Something unexpected went wrong while signing in. The app log has the details."
            : $"GOG didn’t complete the sign-in: {reason}";

        return $"""
            {whatHappened}

            Nothing was changed. Check your internet connection and try again.
            """;
    }

    /// <summary>
    /// Title of the My Games question, asked when GOG refuses to list a game's files without a sign-in.
    /// </summary>
    public static string SignInToListFilesTitle(string gameName) => $"Sign in to GOG to check your {gameName} files?";

    /// <summary>
    /// Markdown of the My Games question.
    /// </summary>
    public static string SignInToListFilesMarkdown(string gameName)
    {
        return $"""
            GOG wants you to sign in before it lists the files in your version of {gameName}. Most GOG games don’t need this.

            With GOG’s list, we know exactly which files in the game folder are original. You sign in on GOG’s website in your browser, so Lilypad never sees your password.

            {SharedByAllGames} You can sign in or out at any time from the GOG button in the top bar.
            """;
    }
}
