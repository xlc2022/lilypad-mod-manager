namespace NexusMods.App.UI;

/// <summary>
/// Top bar button labels that are the same for every game store account (Steam, GOG).
/// </summary>
public static class StoreAccountLabel
{
    public const string SignedInWithoutName = "Signed in";
    public const string NeedsSignIn = "Sign in again";

    // A long account name must not push the other top bar buttons away. The tooltip and the dialog show it in full.
    private const int MaxLength = 24;

    /// <summary>
    /// The account name as shown on a top bar button.
    /// </summary>
    public static string Shorten(string accountName)
    {
        return accountName.Length <= MaxLength ? accountName : accountName[..(MaxLength - 1)] + "…";
    }
}
