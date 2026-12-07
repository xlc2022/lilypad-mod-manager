using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.GOG;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Native;
using NexusMods.Native.Gog;
using NexusMods.Paths;
using NexusMods.Sdk;
using R3;

namespace NexusMods.Networking.GOG;

/// <summary>
/// The one GOG sign-in of the app, used by every GOG game.
/// </summary>
/// <remarks>
/// GOG's sign-in page sends the browser to the app's <c>nxm://gog-auth</c> link with a one-time code
/// (<see cref="ReceiveCode"/>); the Rust library (<see cref="NativeGog"/>) trades it for tokens and keeps them.
/// </remarks>
public sealed class GogAccount : IGogAccount, IDisposable
{
    private readonly ILogger<GogAccount> _logger;
    private readonly IOSInterop _osInterop;
    private readonly ReactiveProperty<GogAccountState> _state;
    private readonly SemaphoreSlim _signInLock = new(1, 1);
    private Channel<string> _codes = Channel.CreateUnbounded<string>();

    /// <summary>
    /// Constructor.
    /// </summary>
    public GogAccount(ILogger<GogAccount> logger, IOSInterop osInterop, IFileSystem fileSystem)
    {
        _logger = logger;
        _osInterop = osInterop;
        Folder = (fileSystem.GetKnownPath(KnownPath.LocalApplicationDataDirectory) / "LilypadModManager" / "gog").ToString();
        _state = new ReactiveProperty<GogAccountState>(ReadState());
    }

    /// <summary>
    /// Folder of the saved sign-in.
    /// </summary>
    internal string Folder { get; }

    /// <inheritdoc />
    public GogAccountState Current => _state.Value;

    /// <inheritdoc />
    public Observable<GogAccountState> State => _state;

    /// <summary>
    /// A code from the <c>nxm://gog-auth</c> link GOG's sign-in page opened.
    /// </summary>
    public void ReceiveCode(NXMGogAuthUrl url) => _codes.Writer.TryWrite(url.Code);

    /// <inheritdoc />
    public async Task<GogAccountState> SignInAsync(CancellationToken cancellationToken = default)
    {
        await _signInLock.WaitAsync(cancellationToken);
        try
        {
            // Codes from an earlier, abandoned sign-in are stale
            _codes = Channel.CreateUnbounded<string>();
            var code = _codes.Reader.ReadAsync(cancellationToken).AsTask();
            _osInterop.OpenUri(NativeGog.LoginUrl());

            GogAccountStatus status;
            try
            {
                var received = await code;
                status = await Task.Run(() => NativeGog.SignIn(Folder, received, cancellationToken), cancellationToken);
            }
            catch (NativeCallException e)
            {
                throw new GogAccountException($"GOG didn't complete the sign-in: {e.Message}", e);
            }

            _state.Value = ToState(status, needsSignIn: false);
            _logger.LogInformation("Signed in to GOG");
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
            _state.Value = ToState(await Task.Run(() => NativeGog.SignOut(Folder)), needsSignIn: false);
            _logger.LogInformation("Signed out of GOG");
        }
        finally
        {
            _signInLock.Release();
        }
    }

    /// <summary>
    /// A usable access token, or <c>null</c> when nobody is signed in or GOG refused the saved sign-in.
    /// </summary>
    internal async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        GogAccessToken token;
        try
        {
            token = await Task.Run(() => NativeGog.AccessToken(Folder, cancellationToken), cancellationToken);
        }
        catch (NativeCallException e)
        {
            throw new GogAccountException($"Couldn't reach GOG: {e.Message}", e);
        }

        if (token.Rejected) MarkRejected();
        return token.AccessToken;
    }

    /// <summary>
    /// GOG refused the saved sign-in, which the Rust library already forgot.
    /// </summary>
    public void MarkRejected()
    {
        _logger.LogWarning("GOG refused the saved sign-in");
        _state.Value = Current with { IsSignedIn = false, NeedsSignIn = true };
    }

    private GogAccountState ReadState()
    {
        try
        {
            return ToState(NativeGog.Status(Folder), needsSignIn: false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Couldn't read the saved GOG sign-in");
            return GogAccountState.SignedOut;
        }
    }

    private static GogAccountState ToState(GogAccountStatus status, bool needsSignIn)
        => status.SignedIn ? new GogAccountState(true, status.UserName, status.UserId, needsSignIn) : GogAccountState.SignedOut with { NeedsSignIn = needsSignIn };

    /// <inheritdoc />
    public void Dispose()
    {
        _state.Dispose();
        _signInLock.Dispose();
    }
}
