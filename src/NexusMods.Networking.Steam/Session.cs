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
public sealed class Session : ISteamSession, IDisposable
{
    /// <summary>
    /// How long Steam gets to accept a connection, and then to answer a log on. Waiting for the user to scan a QR code
    /// has no limit.
    /// </summary>
    internal TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(30);

    private volatile bool _isLoggedOn = false;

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
    internal readonly ResiliencePipeline _pipeline;

    /// <summary>
    /// Steam allows one session for each combination of login id, account and public IP, and by default every program on
    /// a machine gets the same id. An id of its own keeps this session apart from the Steam client, and from the app on
    /// another machine of the same network.
    /// </summary>
    private readonly uint _loginId = (uint)Random.Shared.NextInt64(1, uint.MaxValue);

    /// <summary>
    /// The log on that is under way, shared by everyone who waits for it.
    /// </summary>
    private LogOnAttempt? _logOn;
    private readonly Lock _logOnLock = new();
    private readonly Timer _answerTimer;

    private readonly CancellationTokenSource _disposed = new();
    private Task? _callbackLoop;

    public Session(ILogger<Session> logger, IAuthInterventionHandler handler, SteamAccount account) : this(logger, handler, account, configure: null) { }

    internal Session(ILogger<Session> logger, IAuthInterventionHandler handler, SteamAccount account, Action<ISteamConfigurationBuilder>? configure)
    {
        _logger = logger;
        _handler = handler;
        _account = account;

        var steamConfiguration = SteamConfiguration.Create(configurator =>
        {
            // The client will dispose of these on its own
            configurator.WithHttpClientFactory(_ => new HttpClient());
            configure?.Invoke(configurator);
        });
        _steamClient = new SteamClient(steamConfiguration);
        _steamUser = _steamClient.GetHandler<SteamUser>()!;
        _steamApps = _steamClient.GetHandler<SteamApps>()!;
        _steamContent = _steamClient.GetHandler<SteamContent>()!;
        _cdnClient = new Client(_steamClient);
        _cdnPool = new CDNPool(GetContentServers, GetCDNAuthToken);
        
        // Some parts of this interface use callbacks instead of more natural async methods. So we need to register
        // those callbacks here.
        _callbacks = new CallbackManager(_steamClient);
        _callbacks.Subscribe((SteamClient.ConnectedCallback _) => Task.Run(ConnectedCallback));
        _callbacks.Subscribe((SteamClient.DisconnectedCallback callback) => DisconnectedCallback(callback));
        _callbacks.Subscribe((SteamUser.LoggedOnCallback callback) => LoggedOnCallback(callback));
        _callbacks.Subscribe((SteamUser.LoggedOffCallback callback) => LoggedOffCallback(callback));

        _answerTimer = new Timer(_ => FailLogOn(new SteamAccountException("Steam didn't answer in time. Check your internet connection and try again.")));

        _pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                // Network and CDN errors are retried. A refusal from Steam is an answer: asking again gets the same
                // answer, and only makes the caller wait. So is a failed sign-in: the next try could ask for a QR code.
                ShouldHandle = new PredicateBuilder().Handle<Exception>(e => e is not SteamRefusedException and not SteamAccountException and not OperationCanceledException),
            })
            .AddTimeout(TimeSpan.FromSeconds(10))
            .Build();
    }

    /// <summary>
    /// The CDN client, used for downloading game data.
    /// </summary>
    internal Client CDNClient => _cdnClient;
    
    /// <summary>
    /// The CDN pool, used for downloading game data.
    /// </summary>
    internal CDNPool CDNPool => _cdnPool;

    private void LoggedOnCallback(SteamUser.LoggedOnCallback callback)
    {
        if (callback.Result == EResult.OK)
        {
            _isLoggedOn = true;
            _logger.LogInformation("Logged on to Steam network.");
            FinishLogOn(error: null);
            return;
        }

        _logger.LogWarning("Steam refused the log on: {Result} ({ExtendedResult})", callback.Result, callback.ExtendedResult);
        if (callback.Result is EResult.AccessDenied or EResult.InvalidPassword or EResult.Expired or EResult.Revoked or EResult.InvalidSignature)
        {
            _account.MarkRejected();
            FailLogOn(new SteamAccountException("Steam didn't accept the saved sign-in. Sign in to Steam again."));
        }
        else
        {
            FailLogOn(new SteamAccountException($"Steam refused the sign-in ({callback.Result})."));
        }
    }

    private void LoggedOffCallback(SteamUser.LoggedOffCallback callback)
    {
        // The next request connects again
        _logger.LogInformation("Steam ended the session: {Result}", callback.Result);
        _isLoggedOn = false;
        FailLogOn(new SteamAccountException($"Steam ended the session ({callback.Result})."));
    }

    private void DisconnectedCallback(SteamClient.DisconnectedCallback callback)
    {
        // The next request connects again
        _isLoggedOn = false;
        _logger.LogInformation("Disconnected from Steam network.");

        // A disconnect of our own belongs to an earlier connection, and whoever waited for that one was told why
        if (!callback.UserInitiated)
            FinishLogOn(new SteamAccountException("Couldn't connect to Steam, or the connection was lost. Check your internet connection and try again."));
    }

    /// <summary>
    /// Ends the log on that is under way, if there is one, and tells everyone who waits for it.
    /// </summary>
    private bool FinishLogOn(Exception? error)
    {
        LogOnAttempt? logOn;
        lock (_logOnLock)
        {
            logOn = _logOn;
            _logOn = null;
            _answerTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        if (logOn is null) return false;
        if (error is null)
        {
            logOn.Completion.TrySetResult();
        }
        else
        {
            logOn.Completion.TrySetException(error);
            // Marks the error as seen, for when nobody waits any more
            _ = logOn.Completion.Task.Exception;
        }

        // Stops a pending QR code sign-in, which also hides the code
        logOn.Ended.Cancel();
        return true;
    }

    private void FailLogOn(Exception error)
    {
        if (FinishLogOn(error)) _steamClient.Disconnect();
    }

    private sealed class LogOnAttempt
    {
        public readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Ended = new();
    }

    /// <summary>
    /// Set while <see cref="SignInWithQrCodeAsync"/> runs: ignore the saved sign-in and show a QR code.
    /// </summary>
    private volatile bool _forceQrCode;

    private async Task ConnectedCallback()
    {
        LogOnAttempt? logOn;
        lock (_logOnLock) logOn = _logOn;
        if (logOn is null)
        {
            // Everyone who waited gave up
            _steamClient.Disconnect();
            return;
        }

        try
        {
            await LogOn(logOn.Ended.Token);
        }
        catch (OperationCanceledException) when (logOn.Ended.IsCancellationRequested)
        {
            _logger.LogInformation("The Steam sign-in was stopped");
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "The Steam sign-in didn't complete");
            FailLogOn(e as SteamAccountException ?? new SteamAccountException($"The Steam sign-in didn't complete: {e.Message}", e));
        }
    }

    private async Task LogOn(CancellationToken cancellationToken)
    {
        var saved = _forceQrCode ? null : _account.GetCredentials();
        if (saved is not null)
        {
            _logger.LogInformation("Using the saved Steam sign-in to log in.");
            SendLogOn(saved.AccountName, saved.RefreshToken, cancellationToken);
        }
        else if (Environment.GetEnvironmentVariable("STEAM_USER") != null)
        {
            _logger.LogInformation("Using environment variables to log in.");
            var authSession = await _steamClient.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
            {
                Username = Environment.GetEnvironmentVariable("STEAM_USER"),
                Password = Environment.GetEnvironmentVariable("STEAM_PASS"),
            });

            StopAnswerTimer(cancellationToken);
            var pollResponse = await authSession.PollingWaitForResultAsync(cancellationToken);
            _account.Save(pollResponse.AccountName, pollResponse.RefreshToken);
            SendLogOn(pollResponse.AccountName, pollResponse.RefreshToken, cancellationToken);
        }
        else
        {
            _logger.LogInformation("No saved auth data, logging in via QR code.");
            var authSession = await _steamClient.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails());

            // From here on it's up to the user
            StopAnswerTimer(cancellationToken);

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
                pollResponse = await authSession.PollingWaitForResultAsync(cancellationToken);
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
                throw new SteamAccountException($"Couldn't save the Steam sign-in: {e.Message}", e);
            }

            SendLogOn(pollResponse.AccountName, pollResponse.RefreshToken, cancellationToken);
        }
    }

    private void SendLogOn(string accountName, string refreshToken, CancellationToken cancellationToken)
    {
        SetAnswerTimer(AnswerTimeout, cancellationToken);
        _steamUser.LogOn(CreateLogOnDetails(accountName, refreshToken));
    }

    internal SteamUser.LogOnDetails CreateLogOnDetails(string accountName, string refreshToken) => new()
    {
        Username = accountName,
        AccessToken = refreshToken,
        LoginID = _loginId,
    };

    private void StopAnswerTimer(CancellationToken logOnEnded) => SetAnswerTimer(Timeout.InfiniteTimeSpan, logOnEnded);

    /// <summary>
    /// Changes the time limit of a log on, unless that log on has ended: the timer may be another one's by now.
    /// </summary>
    private void SetAnswerTimer(TimeSpan timeout, CancellationToken logOnEnded)
    {
        lock (_logOnLock)
        {
            logOnEnded.ThrowIfCancellationRequested();
            _answerTimer.Change(timeout, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Handles what Steam sends for as long as the session lives, so a lost connection is noticed whenever it happens.
    /// </summary>
    private async Task RunCallbacks()
    {
        while (!_disposed.IsCancellationRequested)
        {
            try
            {
                await _callbacks.RunWaitCallbackAsync(_disposed.Token);
            }
            catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Failed to handle a message from Steam");
            }
        }
    }

    /// <inheritdoc />
    public async Task Connect(CancellationToken token)
    {
        try
        {
            await ConnectedAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !_isLoggedOn)
        {
            FailLogOn(new SteamAccountException("The Steam sign-in was cancelled."));
            throw;
        }
    }

    public async Task<ProductInfo> GetProductInfoAsync(AppId appId, CancellationToken cancellationToken = default)
    {
        await ConnectedAsync(cancellationToken);

        var jobs = await Answer(_steamApps.PICSGetProductInfo(new SteamApps.PICSRequest(appId.Value), null).ToTask(), cancellationToken);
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
        FinishLogOn(new SteamAccountException("The Steam sign-in was cancelled."));
        _steamClient.Disconnect();

        // Keys and tokens were given to the old account
        _depotKeys.Clear();
        _cdnPool.ForgetAuthTokens();
    }

    /// <summary>
    /// Performs a login if required, returns once the login is complete
    /// </summary>
    private async Task ConnectedAsync(CancellationToken cancellationToken)
    {
        LogOnAttempt logOn;
        lock (_logOnLock)
        {
            if (_isLoggedOn) return;
            if (_logOn is null)
            {
                _callbackLoop ??= Task.Run(RunCallbacks);
                _logOn = new LogOnAttempt();
                _answerTimer.Change(AnswerTimeout, Timeout.InfiniteTimeSpan);
                _steamClient.Connect();
            }

            logOn = _logOn;
        }

        await logOn.Completion.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Waits for Steam's answer to a request. SteamKit cancels requests that got no answer or lost their connection,
    /// which is a failure and not the caller giving up.
    /// </summary>
    private static async Task<T> Answer<T>(Task<T> request, CancellationToken cancellationToken)
    {
        try
        {
            return await request.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Steam didn't answer, or the connection to it was lost.", e);
        }
    }

    private async Task<IReadOnlyCollection<Server>> GetContentServers(CancellationToken cancellationToken)
    {
        await ConnectedAsync(cancellationToken);
        return await Answer(_steamContent.GetServersForSteamPipe(), cancellationToken);
    }

    private async Task<(string Token, DateTime Expiration)> GetCDNAuthToken(AppId appId, DepotId depotId, string host, CancellationToken cancellationToken)
    {
        await ConnectedAsync(cancellationToken);
        var answer = await Answer(_steamContent.GetCDNAuthToken(appId.Value, depotId.Value, host), cancellationToken);
        if (answer.Result != EResult.OK)
            throw new Exception($"Failed to get CDN auth token for depot {depotId.Value}");

        return (answer.Token, answer.Expiration);
    }

    /// <summary>
    /// Gets the code to download a manifest with. Steam accepts a code for a few minutes only, so ask for a new one for
    /// every download.
    /// </summary>
    public async Task<ulong> GetManifestRequestCodeAsync(AppId appId, DepotId depotId, ManifestId manifestId, string branch, CancellationToken cancellationToken = default)
    {
        await ConnectedAsync(cancellationToken);

        var requestCodeResult = await Answer(_steamContent.GetManifestRequestCode(depotId.Value, appId.Value, manifestId.Value, branch), cancellationToken);
        if (requestCodeResult == 0)
        {
            _logger.LogWarning("Steam gave no request code for depot {DepotId} manifest {ManifestId} of app {AppId} on branch {Branch}", depotId.Value, manifestId.Value, appId.Value, branch);
            throw new FailedToGetRequestCode(appId, depotId, manifestId, branch);
        }

        _logger.LogInformation("Got request code for depot {DepotId} manifest {ManifestId}", depotId.Value, manifestId.Value);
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

        var key = await Answer(_steamApps.GetDepotDecryptionKey(depotId.Value, appId.Value).ToTask(), cancellationToken);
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
        return await _pipeline.ExecuteAsync(async token =>
            {
                var requestCode = await GetManifestRequestCodeAsync(appId, depotId, manifestId, branch, token);
                var depotKey = await GetDepotKey(appId, depotId, token);
                var manifest = await _cdnPool.Download(appId, depotId, (server, cdnAuthToken) =>
                    _cdnClient.DownloadManifestAsync(depotId.Value, manifestId.Value, requestCode, server, depotKey, cdnAuthToken: cdnAuthToken), token);
                return ManifestParser.Parse(manifest);
            }, token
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

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed.Cancel();
        FinishLogOn(new ObjectDisposedException(nameof(Session)));
        _steamClient.Disconnect();
        _answerTimer.Dispose();
    }
}
