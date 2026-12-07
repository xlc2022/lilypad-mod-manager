using R3;

namespace NexusMods.Abstractions.Steam;

/// <summary>
/// The Steam account the app is signed in to. One sign-in is shared by every Steam game.
/// </summary>
/// <remarks>
/// Signing in, the saved sign-in and signing out are done by the Rust library (<c>native/lilypad_core/src/steam_auth.rs</c>).
/// The saved sign-in lives in the app's data folder and is never part of an exported setup.
/// </remarks>
public interface ISteamAccount
{
    /// <summary>
    /// The current state. Read from disk when the app starts and updated on every change.
    /// </summary>
    SteamAccountState Current { get; }

    /// <summary>
    /// The current state, then every change. Changes can arrive on any thread.
    /// </summary>
    Observable<SteamAccountState> State { get; }

    /// <summary>
    /// Signs in by showing a QR code (through <see cref="IAuthInterventionHandler"/>) to scan with the Steam mobile app,
    /// and saves the sign-in. Replaces an earlier sign-in. Completes when the code was approved.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token was cancelled (for example, the code window was closed).</exception>
    /// <exception cref="SteamAccountException">Steam refused or couldn't be reached.</exception>
    Task<SteamAccountState> SignInAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets the saved sign-in on this computer and disconnects from Steam.
    /// </summary>
    Task SignOutAsync();
}

/// <summary>
/// State of the Steam sign-in.
/// </summary>
/// <param name="IsSignedIn">A sign-in is saved on this computer.</param>
/// <param name="AccountName">The Steam account name (the one used to sign in, not the profile name).</param>
/// <param name="SteamId">SteamID64 of the account, or 0 when unknown.</param>
/// <param name="ExpiresAt">When the saved sign-in stops working, if known. Steam sign-ins last about 200 days.</param>
/// <param name="NeedsSignIn">Steam rejected the saved sign-in (expired or revoked); the user has to sign in again.</param>
public record SteamAccountState(bool IsSignedIn, string? AccountName, ulong SteamId, DateTimeOffset? ExpiresAt, bool NeedsSignIn)
{
    /// <summary>
    /// Not signed in.
    /// </summary>
    public static readonly SteamAccountState SignedOut = new(false, null, 0, null, false);

    /// <summary>
    /// True when signed in and the sign-in can still be used.
    /// </summary>
    public bool IsUsable => IsSignedIn && !NeedsSignIn && (ExpiresAt is null || ExpiresAt > DateTimeOffset.UtcNow);
}

/// <summary>
/// Steam refused a sign-in or a request, or couldn't be reached.
/// </summary>
public class SteamAccountException(string message, Exception? inner = null) : Exception(message, inner);
