using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Steam;
using NexusMods.Native;
using NexusMods.Native.Steam;
using NexusMods.Paths;
using R3;

namespace NexusMods.Networking.Steam;

/// <summary>
/// The one Steam sign-in of the app, used by every Steam game.
/// </summary>
/// <remarks>
/// The saved sign-in is read and written by the Rust library (<see cref="NativeSteamAccount"/>). The QR code sign-in
/// itself and the Steam connection are SteamKit2's, in <see cref="Session"/>.
/// </remarks>
public sealed class SteamAccount : ISteamAccount, IDisposable
{
    private readonly ILogger<SteamAccount> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly string _folder;
    private readonly ReactiveProperty<SteamAccountState> _state;
    private readonly SemaphoreSlim _signInLock = new(1, 1);

    /// <summary>
    /// Constructor.
    /// </summary>
    public SteamAccount(ILogger<SteamAccount> logger, IServiceProvider serviceProvider, IFileSystem fileSystem)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _folder = (fileSystem.GetKnownPath(KnownPath.LocalApplicationDataDirectory) / "LilypadModManager" / "steam").ToString();
        _state = new ReactiveProperty<SteamAccountState>(ReadState());
    }

    /// <inheritdoc />
    public SteamAccountState Current => _state.Value;

    /// <inheritdoc />
    public Observable<SteamAccountState> State => _state;

    // Resolved late: the session needs this class to log on
    private Session Session => (Session)_serviceProvider.GetRequiredService<ISteamSession>();

    /// <inheritdoc />
    public async Task<SteamAccountState> SignInAsync(CancellationToken cancellationToken = default)
    {
        await _signInLock.WaitAsync(cancellationToken);
        try
        {
            await Session.SignInWithQrCodeAsync(cancellationToken);
            return Current;
        }
        finally
        {
            _signInLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task SignOutAsync()
    {
        await _signInLock.WaitAsync();
        try
        {
            Session.Disconnect();
            Publish(await Task.Run(() => NativeSteamAccount.SignOut(_folder)), needsSignIn: false);
            _logger.LogInformation("Signed out of Steam");
        }
        finally
        {
            _signInLock.Release();
        }
    }

    /// <summary>
    /// The saved account name and token, or <c>null</c> when nobody is signed in.
    /// </summary>
    internal SteamCredentials? GetCredentials()
    {
        try
        {
            return NativeSteamAccount.Credentials(_folder);
        }
        catch (NativeCallException e)
        {
            _logger.LogWarning(e, "Couldn't read the saved Steam sign-in");
            return null;
        }
    }

    /// <summary>
    /// Saves a new sign-in.
    /// </summary>
    internal void Save(string accountName, string refreshToken)
    {
        Publish(NativeSteamAccount.Save(_folder, accountName, refreshToken), needsSignIn: false);
        _logger.LogInformation("Signed in to Steam");
    }

    /// <summary>
    /// Steam refused the saved sign-in (expired or revoked). It is forgotten, and the account is marked as needing a
    /// new sign-in so the UI can say so.
    /// </summary>
    internal void MarkRejected()
    {
        var previous = Current;
        try
        {
            NativeSteamAccount.SignOut(_folder);
        }
        catch (NativeCallException e)
        {
            _logger.LogWarning(e, "Couldn't forget the rejected Steam sign-in");
        }

        _state.Value = previous with { IsSignedIn = false, NeedsSignIn = true };
    }

    private SteamAccountState ReadState()
    {
        try
        {
            return ToState(NativeSteamAccount.Status(_folder), needsSignIn: false);
        }
        catch (Exception e)
        {
            // Includes the native library failing to load: the app still starts, just signed out
            _logger.LogWarning(e, "Couldn't read the saved Steam sign-in");
            return SteamAccountState.SignedOut;
        }
    }

    private void Publish(SteamAccountStatus status, bool needsSignIn) => _state.Value = ToState(status, needsSignIn);

    private static SteamAccountState ToState(SteamAccountStatus status, bool needsSignIn)
    {
        if (!status.SignedIn) return needsSignIn ? SteamAccountState.SignedOut with { NeedsSignIn = true } : SteamAccountState.SignedOut;
        var expiresAt = status.ExpiresAt is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null;
        return new SteamAccountState(true, status.AccountName, status.SteamId, expiresAt, needsSignIn);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _state.Dispose();
        _signInLock.Dispose();
    }
}
