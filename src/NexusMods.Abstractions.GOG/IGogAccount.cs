using R3;

namespace NexusMods.Abstractions.GOG;

/// <summary>
/// The GOG account the app is signed in to. One sign-in is shared by every GOG game.
/// </summary>
/// <remarks>
/// Most GOG games' file lists are public, so checking game files usually needs no sign-in. Signing in, the saved
/// sign-in and signing out are done by the Rust library (<c>native/lilypad_core/src/gog_account.rs</c>). The saved
/// sign-in lives in the app's data folder and is never part of an exported setup.
/// </remarks>
public interface IGogAccount
{
    /// <summary>
    /// The current state.
    /// </summary>
    GogAccountState Current { get; }

    /// <summary>
    /// The current state, then every change. Changes can arrive on any thread.
    /// </summary>
    Observable<GogAccountState> State { get; }

    /// <summary>
    /// Opens GOG's sign-in page in the browser and completes when GOG sends the browser back to the app.
    /// Replaces an earlier sign-in.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="GogAccountException">GOG refused the sign-in or couldn't be reached.</exception>
    Task<GogAccountState> SignInAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets the saved sign-in on this computer.
    /// </summary>
    Task SignOutAsync();

    /// <summary>
    /// GOG refused the saved sign-in (the Rust library already forgot it): shows that a new sign-in is needed.
    /// </summary>
    void MarkRejected();
}

/// <summary>
/// State of the GOG sign-in.
/// </summary>
/// <param name="IsSignedIn">A sign-in is saved on this computer.</param>
/// <param name="UserName">The GOG user name, when known.</param>
/// <param name="UserId">The GOG user id, or 0.</param>
/// <param name="NeedsSignIn">GOG refused the saved sign-in; the user has to sign in again.</param>
public record GogAccountState(bool IsSignedIn, string? UserName, ulong UserId, bool NeedsSignIn)
{
    /// <summary>
    /// Not signed in.
    /// </summary>
    public static readonly GogAccountState SignedOut = new(false, null, 0, false);
}

/// <summary>
/// GOG refused a sign-in or a request, or couldn't be reached.
/// </summary>
public class GogAccountException(string message, Exception? inner = null) : Exception(message, inner);
