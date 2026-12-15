using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Steam;
using NexusMods.Abstractions.Steam.DTOs;
using NexusMods.Abstractions.Steam.Values;
using NexusMods.Networking.Steam.Exceptions;
using NexusMods.Paths;
using NexusMods.Sdk.IO;
using Polly;
using Polly.Retry;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.CDN;

namespace NexusMods.Networking.Steam;

/// <summary>
/// Base class for a Steam session. Steam works in a rather strange way. Internally it communicates
/// via websockets. This means that many of the operations require sending a message, then listening
/// on a separate callback handler for the response. This class attempts to abstract this process and
/// provide a cleaner interface for other parts of the app.
/// </summary>
public class Session : ISteamSession
{
    private bool _isConnected = false;
    private bool _isLoggedOn = false;

    internal readonly ILogger<Session> _logger;
    private readonly IAuthInterventionHandler _handler;

    /// <summary>
    /// Base steam component, this is used for communicating with the Steam network.
    /// </summary>
    private readonly SteamClient _steamClient;
    
    /// <summary>
    /// The component used for user related operations.
    /// </summary>
    private readonly SteamUser _steamUser;
    
    /// <summary>
    /// The component used for getting information about apps (games)
    /// </summary>
    private readonly SteamApps _steamApps;
    
    /// <summary>
    /// Component for getting content information (actual game data)
    /// </summary>
    private readonly SteamContent _steamContent;
    
    /// <summary>
    /// CDN data, used to get download locations for game data.
    /// </summary>
    private readonly Client _cdnClient;

    private readonly CallbackManager _callbacks;
    private readonly SteamAccount _account;
    private readonly CDNPool _cdnPool;

    private ConcurrentDictionary<(AppId, DepotId), byte[]> _depotKeys = new();
    private ConcurrentDictionary<(AppId, DepotId, ManifestId, string Branch), ulong> _manifestRequestCodes = new();
    internal readonly ResiliencePipeline _pipeline;

    public Session(ILogger<Session> logger, IAuthInterventionHandler handler, SteamAccount account)
    {
        _logger = logger;
        _handler = handler;
        _account = account;

        var steamConfiguration = SteamConfiguration.Create(configurator =>
        {
            // The client will dispose of these on its own
            configurator.WithHttpClientFactory(_ => new HttpClient());
        });
        _steamClient = new SteamClient(steamConfiguration);
        _steamUser = _steamClient.GetHandler<SteamUser>()!;
        _steamApps = _steamClient.GetHandler<SteamApps>()!;
        _steamContent = _steamClient.GetHandler<SteamContent>()!;
        _cdnClient = new Client(_steamClient);
        _cdnPool = new CDNPool(this);
        
        // Some parts of this interface use callbacks instead of more natural async methods. So we need to register
        // those callbacks here.
        _callbacks = new CallbackManager(_steamClient);
        _callbacks.Subscribe(WrapAsync<SteamClient.ConnectedCallback>(ConnectedCallback));
        _callbacks.Subscribe(WrapAsync<SteamClient.DisconnectedCallback>(DisconnectedCallback));
        _callbacks.Subscribe(WrapAsync<SteamUser.LoggedOnCallback>(LoggedOnCallback));
        _callbacks.Subscribe(WrapAsync<SteamApps.LicenseListCallback>(LicenseListCallback));

        _pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                // Network and CDN errors are retried. A refusal from Steam is an answer: asking again gets the same
                // answer, and only makes the caller wait.
                ShouldHandle = new PredicateBuilder().Handle<Exception>(e => e is not SteamRefusedException and not OperationCanceledException),
            })
            .AddTimeout(TimeSpan.FromSeconds(10))
            .Build();
    }

    /// <summary>
    /// The Steam Content module
    /// </summary>
    internal SteamContent Content => _steamContent;
    
    /// <summary>
    /// The CDN client, used for downloading game data.
    /// </summary>
    internal Client CDNClient => _cdnClient;
    
    /// <summary>
    /// The CDN pool, used for downloading game data.
    /// </summary>
    internal CDNPool CDNPool => _cdnPool;

    private Task LicenseListCallback(SteamApps.LicenseListCallback arg)
    {
        return Task.CompletedTask;
    }
    
    private Task LoggedOnCallback(SteamUser.LoggedOnCallback callback)
    {
        if (callback.Result == EResult.OK)
        {
            _isLoggedOn = true;
            _logger.LogInformation("Logged on to Steam network.");
            return Task.CompletedTask;
        }

        _logger.LogWarning("Steam refused the log on: {Result} ({ExtendedResult})", callback.Result, callback.ExtendedResult);
        if (callback.Result is EResult.AccessDenied or EResult.InvalidPassword or EResult.Expired or EResult.Revoked or EResult.InvalidSignature)
        {
            _account.MarkRejected();
            _loginError = new SteamAccountException("Steam didn't accept the saved sign-in. Sign in to Steam again.");
        }
        else
        {
            _loginError = new SteamAccountException($"Steam refused the sign-in ({callback.Result}).");
        }

        _steamClient.Disconnect();
        return Task.CompletedTask;
    }

    private Task DisconnectedCallback(SteamClient.DisconnectedCallback callback)
    {
        // The next request connects again
        _isConnected = false;
        _isLoggedOn = false;
        _logger.LogInformation("Disconnected from Steam network.");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Why the last log on failed; thrown to the caller waiting for it, then cleared.
    /// </summary>
    private volatile Exception? _loginError;

    /// <summary>
    /// Set while <see cref="SignInWithQrCodeAsync"/> runs: ignore the saved sign-in and show a QR code.
    /// </summary>
    private volatile bool _forceQrCode;

    private async Task ConnectedCallback(SteamClient.ConnectedCallback callback)
    {
        _isConnected = true;
        var saved = _forceQrCode ? null : _account.GetCredentials();
        if (saved is not null)
        {
            _logger.LogInformation("Using the saved Steam sign-in to log in.");

            _steamUser.LogOn(new SteamUser.LogOnDetails
                {
                    Username = saved.AccountName,
                    AccessToken = saved.RefreshToken,
                }
            );
        }
        else if (Environment.GetEnvironmentVariable("STEAM_USER") != null)
        {
            _logger.LogInformation("Using environment variables to log in.");
            var authSession = await _steamClient.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
            {
                Username = Environment.GetEnvironmentVariable("STEAM_USER"),
                Password = Environment.GetEnvironmentVariable("STEAM_PASS"),
            });
            
            var pollResponse = await authSession.PollingWaitForResultAsync();
            _account.Save(pollResponse.AccountName, pollResponse.RefreshToken);
            
            _steamUser.LogOn(new SteamUser.LogOnDetails
                {
                    Username = pollResponse.AccountName,
                    AccessToken = pollResponse.RefreshToken,
                }
            );
        }
        else
        {
            _logger.LogInformation("No saved auth data, logging in via QR code.");
            var authSession = await _steamClient.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails());

            // Each shown QR code gets a token that is cancelled when the code is replaced or the login ends,
            // so the handler can hide it (see IAuthInterventionHandler.ShowQRCode)
            var qrCodeCts = new CancellationTokenSource();
            authSession.ChallengeURLChanged = () =>
            {
                var previous = Interlocked.Exchange(ref qrCodeCts, new CancellationTokenSource());
                previous.Cancel();
                _handler.ShowQRCode(new Uri(authSession.ChallengeURL, UriKind.Absolute), qrCodeCts.Token);
            };

            _handler.ShowQRCode(new Uri(authSession.ChallengeURL, UriKind.Absolute), qrCodeCts.Token);

            AuthPollResult pollResponse;
            try
            {
                pollResponse = await authSession.PollingWaitForResultAsync(_loginCancellation.Token);
            }
            catch (Exception e)
            {
                // Let the next Connect start over with a fresh QR code
                _logger.LogInformation(e, "Steam QR code login did not complete");
                if (e is not OperationCanceledException)
                    _loginError = new SteamAccountException($"The Steam sign-in didn't complete: {e.Message}", e);
                _isConnected = false;
                _steamClient.Disconnect();
                return;
            }
            finally
            {
                qrCodeCts.Cancel();
            }

            try
            {
                _account.Save(pollResponse.AccountName, pollResponse.RefreshToken);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Couldn't save the Steam sign-in");
                _loginError = new SteamAccountException($"Couldn't save the Steam sign-in: {e.Message}", e);
                _isConnected = false;
                _steamClient.Disconnect();
                return;
            }

            
            _steamUser.LogOn(new SteamUser.LogOnDetails
                {
                    Username = pollResponse.AccountName,
                    AccessToken = pollResponse.RefreshToken,
                }
            );
        }
    }

    /// <summary>
    /// Wraps an async action in a synchronous action.
    /// </summary>
    private Action<T> WrapAsync<T>(Func<T, Task> action)
    {
        return arg => Task.Run(async () => await action(arg));
    }

    /// <summary>
    /// Cancelled when a caller gives up waiting for a QR code login, so the login stops polling.
    /// </summary>
    private CancellationTokenSource _loginCancellation = new();

    /// <inheritdoc />
    public async Task Connect(CancellationToken token)
    {
        try
        {
            await ConnectedAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !_isLoggedOn)
        {
            // Stop a pending QR code login, which also hides the code
            var previous = Interlocked.Exchange(ref _loginCancellation, new CancellationTokenSource());
            await previous.CancelAsync();
            throw;
        }
    }

    public async Task<ProductInfo> GetProductInfoAsync(AppId appId, CancellationToken cancellationToken = default)
    {
        await ConnectedAsync(cancellationToken);

        var jobs = await _steamApps.PICSGetProductInfo(new SteamApps.PICSRequest(appId.Value), null);
        if (jobs.Failed) throw new Exception($"Failed to get product info for app `{appId}`");

        var results = jobs.Results;
        if (results is null || results.Count == 0) throw new Exception($"Found no product info for app `{appId}`");

        return ProductInfoParser.Parse(results[0]);
    }

    /// <summary>
    /// Signs in with a new QR code even when a sign-in is saved, and saves the new one. Disconnects first.
    /// </summary>
    internal async Task SignInWithQrCodeAsync(CancellationToken cancellationToken)
    {
        Disconnect();
        _forceQrCode = true;
        try
        {
            await Connect(cancellationToken);
        }
        finally
        {
            _forceQrCode = false;
        }
    }

    /// <summary>
    /// Logs off and disconnects. The next request connects again with whatever sign-in is saved then.
    /// </summary>
    internal void Disconnect()
    {
        if (_isLoggedOn) _steamUser.LogOff();
        _isLoggedOn = false;
        _isConnected = false;
        _loginError = null;
        _steamClient.Disconnect();

        // Keys and request codes were given to the old account
        _depotKeys.Clear();
        _manifestRequestCodes.Clear();
    }

    /// <summary>
    /// Performs a login if required, returns once the login is complete
    /// </summary>
    private async Task ConnectedAsync(CancellationToken cancellationToken)
    {
        if (!_isConnected)
        {
            _loginError = null;
            _isConnected = true;
            _steamClient.Connect();
        }
        
        while (!_isLoggedOn)
        {
            if (_loginError is { } error)
            {
                _loginError = null;
                throw error;
            }

            await _callbacks.RunWaitCallbackAsync(cancellationToken);
        }
    }

    public async Task<ulong> GetManifestRequestCodeAsync(AppId appId, DepotId depotId, ManifestId manifestId, string branch, CancellationToken cancellationToken = default)
    {
        if (_manifestRequestCodes.TryGetValue((appId, depotId, manifestId, branch), out var found))
            return found;
        await ConnectedAsync(cancellationToken);

        var requestCodeResult = await _steamContent.GetManifestRequestCode(depotId.Value, appId.Value, manifestId.Value, branch).WaitAsync(cancellationToken);
        if (requestCodeResult == 0)
        {
            _logger.LogWarning("Steam gave no request code for depot {DepotId} manifest {ManifestId} of app {AppId} on branch {Branch}", depotId.Value, manifestId.Value, appId.Value, branch);
            throw new FailedToGetRequestCode(appId, depotId, manifestId, branch);
        }

        _logger.LogInformation("Got request code for depot {DepotId} manifest {ManifestId}", depotId.Value, manifestId.Value);

        _manifestRequestCodes.TryAdd((appId, depotId, manifestId, branch), requestCodeResult);
        return requestCodeResult;
    }

    /// <summary>
    /// Get a depot decryption key for a given depot.
    /// </summary>
    public async Task<byte[]> GetDepotKey(AppId appId, DepotId depotId, CancellationToken cancellationToken = default)
    {
        // Try to get the cached key first
        if (_depotKeys.TryGetValue((appId, depotId), out var keyBytes))
            return keyBytes;
        await ConnectedAsync(cancellationToken);

        var key = await _steamApps.GetDepotDecryptionKey(depotId.Value, appId.Value).ToTask().WaitAsync(cancellationToken);
        if (key.Result != EResult.OK)
        {
            _logger.LogWarning("Steam gave no key for depot {DepotId} of app {AppId}: {Result}", depotId.Value, appId.Value, key.Result);
            throw new FailedToGetDepotKey(appId, depotId, key.Result.ToString());
        }

        _logger.LogInformation("Got depot key for depot {DepotId}", depotId.Value);
        _depotKeys.TryAdd((appId, depotId), key.DepotKey);

        return key.DepotKey;
    }

    public async Task<Manifest> GetManifestContents(AppId appId, DepotId depotId, ManifestId manifestId, string branch, CancellationToken token = default)
    {
        await ConnectedAsync(token);
        return await _pipeline.ExecuteAsync(async token => await _cdnPool.GetManifestContents(appId, depotId, manifestId,
                branch, token
            ), token
        );
    }

    public Stream GetFileStream(AppId appId, Manifest manifest, RelativePath file)
    {
        var chunkedProvider = new DepotChunkProvider(this, appId, manifest.DepotId,
            manifest, file
        );
        // 48 1MB chunks, 32 preloaded
        return new NexusMods.Sdk.IO.ChunkedStream<DepotChunkProvider>(chunkedProvider, capacity: 48, preFetch: 32);
    }
}
