using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.Steam;

/// <summary>
/// Who is signed in to Steam, as <see cref="NativeSteamAccount"/> reads it from the saved sign-in.
/// </summary>
/// <param name="SignedIn">A sign-in is saved.</param>
/// <param name="AccountName">The account name used to sign in.</param>
/// <param name="SteamId">SteamID64 from the token, or 0 when unknown.</param>
/// <param name="ExpiresAt">When the token stops working, in seconds since 1970, if known.</param>
[PublicAPI]
public record SteamAccountStatus(bool SignedIn, string? AccountName, ulong SteamId, long? ExpiresAt);

/// <summary>
/// The saved account name and token, for logging on to Steam.
/// </summary>
[PublicAPI]
public record SteamCredentials(string AccountName, string RefreshToken)
{
    /// <inheritdoc />
    public override string ToString() => $"{nameof(SteamCredentials)} {{ {nameof(AccountName)} = {AccountName} }}";
}

/// <summary>
/// The saved Steam sign-in, shared by every Steam game, kept by the Rust library
/// (<c>native/lilypad_core/src/steam_account.rs</c>) in one file inside <c>folder</c>.
/// </summary>
[PublicAPI]
public static class NativeSteamAccount
{
    /// <summary>
    /// Who is signed in. A missing or damaged file counts as signed out.
    /// </summary>
    /// <exception cref="NativeCallException">The file couldn't be read.</exception>
    public static SteamAccountStatus Status(string folder)
        => Deserialize<SteamAccountStatus>(LilypadCore.SteamAccountStatus(Request(folder)));

    /// <summary>
    /// The saved account name and token, or <c>null</c> when nobody is signed in.
    /// </summary>
    public static SteamCredentials? Credentials(string folder)
    {
        if (!Status(folder).SignedIn) return null;
        return Deserialize<SteamCredentials>(LilypadCore.SteamAccountCredentials(Request(folder)));
    }

    /// <summary>
    /// Saves a sign-in, replacing any earlier one.
    /// </summary>
    /// <exception cref="NativeCallException">The file couldn't be written.</exception>
    public static SteamAccountStatus Save(string folder, string accountName, string refreshToken)
    {
        var request = JsonSerializer.SerializeToUtf8Bytes(new SaveRequest(folder, accountName, refreshToken), SetupFingerprint.JsonOptions);
        return Deserialize<SteamAccountStatus>(LilypadCore.SteamAccountSave(request));
    }

    /// <summary>
    /// Forgets the saved sign-in. Signing out when nobody is signed in is not an error.
    /// </summary>
    /// <exception cref="NativeCallException">The file couldn't be deleted.</exception>
    public static SteamAccountStatus SignOut(string folder)
        => Deserialize<SteamAccountStatus>(LilypadCore.SteamAccountSignOut(Request(folder)));

    private static byte[] Request(string folder) => JsonSerializer.SerializeToUtf8Bytes(new AccountRequest(folder), SetupFingerprint.JsonOptions);

    private static T Deserialize<T>(byte[] json) => JsonSerializer.Deserialize<T>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");

    private record AccountRequest(string Folder);

    private record SaveRequest(string Folder, string AccountName, string RefreshToken);
}
