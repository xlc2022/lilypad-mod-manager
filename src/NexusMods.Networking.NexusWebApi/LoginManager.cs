using System.Diagnostics;
using DynamicData.Aggregation;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.DTOs.OAuth;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.Query;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Networking.NexusWebApi.Auth;
using NexusMods.Sdk;
using NexusMods.Sdk.Threading;
using R3;

namespace NexusMods.Networking.NexusWebApi;
using UserInDb = NexusMods.Abstractions.NexusModsLibrary.Models.User;

/// <summary>
/// Component for handling login and logout from the Nexus Mods
/// </summary>
[PublicAPI]
public sealed class LoginManager : IDisposable, ILoginManager
{
    private readonly ILogger<LoginManager> _logger;
    private readonly OAuth _oauth;
    private readonly NexusApiClient _nexusApiClient;
    private readonly IAuthenticatingMessageFactory _msgFactory;

    private readonly BehaviorSubject<UserInfo?> _userInfo = new(initialValue: null);

    /// <inheritdoc/>
    public Observable<UserInfo?> UserInfoObservable => _userInfo;

    /// <inheritdoc/>
    public UserInfo? UserInfo => _userInfo.Value;

    private readonly IDisposable _observeDatomDisposable;

    // Timing Constants
    
    /// <summary>
    /// How long UserInfo is cached before requiring refresh (in minutes).
    /// </summary>
    private const int CacheExpiryMinutes = 60;

    /// <summary>
    /// How often to proactively refresh UserInfo to prevent cache expiry (in minutes).
    /// Must be less than CacheExpiryMinutes to prevent cache expiration.
    /// </summary>
    private const int PeriodicRefreshIntervalMinutes = 59;

    /// <summary>
    /// Maximum number of retry attempts when refreshing UserInfo fails.
    /// </summary>
    private const int MaxRefreshRetries = 3;

    /// <summary>
    /// Initial delay between retry attempts when refreshing UserInfo fails (in seconds).
    /// </summary>
    private const int InitialRetryDelaySeconds = 3;

    /// <summary>
    /// Constructor.
    /// </summary>
    public LoginManager(
        IConnection conn,
        NexusApiClient nexusApiClient,
        IAuthenticatingMessageFactory msgFactory,
        OAuth oauth,
        ILogger<LoginManager> logger)
    {
        _oauth = oauth;
        _conn = conn;
        _msgFactory = msgFactory;
        _nexusApiClient = nexusApiClient;
        _logger = logger;

        _observeDatomDisposable = _conn
            .ObserveDatoms(JWTToken.PrimaryAttribute)
            .IsNotEmpty()
            .ToObservable()
            .DistinctUntilChanged()
            .SubscribeAwait(async (hasValue, cancellationToken) =>
            {
                if (!hasValue)
                {
                    ForgetUser();
                    return;
                }

                try
                {
                    await Verify(cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // Tried again when the window gets focus
                    _logger.LogWarning(e, "Couldn't check the saved Nexus Mods sign-in");
                }
            }, awaitOperation: AwaitOperation.Sequential, configureAwait: false);

        // Set up periodic refresh to prevent cache expiry
        _periodicRefreshDisposable = Observable
            .Timer(TimeSpan.FromMinutes(PeriodicRefreshIntervalMinutes), TimeSpan.FromMinutes(PeriodicRefreshIntervalMinutes))
            .SubscribeAwait(async (_, cancellationToken) =>
            {
                await TryRefreshUserInfoSafely(cancellationToken, "periodic update");
            }, configureAwait: false);
    }

    private CachedObject<UserInfo> _cachedUserInfo = new(TimeSpan.FromMinutes(CacheExpiryMinutes));
    private readonly SemaphoreSlim _verifySemaphore = new(initialCount: 1, maxCount: 1);
    private readonly IDisposable _periodicRefreshDisposable;
    private readonly IConnection _conn;

    /// <summary>
    /// Goes up when the user logs out, so a check that was still running doesn't bring them back.
    /// </summary>
    private int _logoutCount;

    private void ForgetUser()
    {
        Interlocked.Increment(ref _logoutCount);
        _cachedUserInfo.Evict();
        _userInfo.OnNext(value: null);
    }

    private async ValueTask<UserInfo?> Verify(CancellationToken cancellationToken)
    {
        var cachedValue = _cachedUserInfo.Get();
        if (cachedValue is not null) return cachedValue;

        using var _ = await _verifySemaphore.WaitAsyncDisposable(cancellationToken);
        cachedValue = _cachedUserInfo.Get();
        if (cachedValue is not null) return cachedValue;

        return await FetchUserInfo(cancellationToken);
    }

    /// <summary>
    /// Asks Nexus Mods who is signed in. The known user is only replaced when that succeeds.
    /// The caller holds <see cref="_verifySemaphore"/>.
    /// </summary>
    private async ValueTask<UserInfo?> FetchUserInfo(CancellationToken cancellationToken)
    {
        var logoutCount = Volatile.Read(ref _logoutCount);

        var isAuthenticated = await _msgFactory.IsAuthenticated();
        if (!isAuthenticated) return null;

        var userInfo = await _msgFactory.Verify(_nexusApiClient, cancellationToken);
        if (userInfo is null || logoutCount != Volatile.Read(ref _logoutCount)) return null;

        _cachedUserInfo.Store(userInfo);
        _userInfo.OnNext(userInfo);

        await AddUserToDb(userInfo);
        return userInfo;
    }

    private async Task RefreshUserInfoWithRetry(CancellationToken cancellationToken)
    {
        const int maxRetries = MaxRefreshRetries;
        var delay = TimeSpan.FromSeconds(InitialRetryDelaySeconds);
        
        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                using (await _verifySemaphore.WaitAsyncDisposable(cancellationToken))
                {
                    if (await FetchUserInfo(cancellationToken) is not null) return; // Success, exit retry loop
                }

                // Logged out, or the sign-in is no longer accepted: nothing to retry
                if (!await _msgFactory.IsAuthenticated()) return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancellation requested, exit gracefully
                return;
            }
            catch (Exception ex) when (attempt < maxRetries - 1)
            {
                _logger.LogWarning(ex, "Error refreshing user info, attempt {Attempt}/{MaxAttempts}", 
                    attempt + 1, maxRetries);
            }

            if (attempt == maxRetries - 1) break;

            // Exponential backoff
            // Base delay: 3s, multiplied by 2^attempt
            // Attempt 0: 3s, Attempt 1: 6s
            var exponentialDelay = TimeSpan.FromMilliseconds(
                delay.TotalMilliseconds * Math.Pow(2, attempt));
            await Task.Delay(exponentialDelay, cancellationToken);
        }
        
        _logger.LogWarning("Failed to refresh user info after {MaxAttempts} attempts", maxRetries);
    }

    private async Task TryRefreshUserInfoSafely(CancellationToken cancellationToken, string context)
    {
        try
        {
            // The user may still be unknown although a sign-in is saved, if Nexus Mods couldn't be reached before
            if (await _msgFactory.IsAuthenticated())
                await RefreshUserInfoWithRetry(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh user info during {Context}", context);
        }
    }

    private async ValueTask AddUserToDb(UserInfo userInfo)
    {
        using var tx = _conn.BeginTransaction();

        var existingDatoms = _conn.Db.Datoms(UserInDb.NexusId, userInfo.UserId.Value);
        Debug.Assert(existingDatoms.Count <= 1, "ID should be unique");

        EntityId entityId;
        if (existingDatoms.TryGetFirst(out var existingDatom))
        {
            entityId = existingDatom.E;
        }
        else
        {
            entityId = tx.TempId();
            tx.Add(entityId, UserInDb.NexusId, userInfo.UserId.Value);
        }

        tx.Add(entityId, UserInDb.Name, userInfo.Name);

        if (userInfo.AvatarUrl is not null)
            tx.Add(entityId, UserInDb.AvatarUri, userInfo.AvatarUrl);

        await tx.Commit();
    }

    /// <inheritdoc />
    public ValueTask<UserInfo?> GetUserInfoAsync(CancellationToken token) => Verify(token);

    /// <inheritdoc />
    public async Task<bool> GetIsUserLoggedInAsync(CancellationToken token = default)
    {
        return await GetUserInfoAsync(token) is not null;
    }

    /// <summary>
    /// Enables automatic refresh of user info based on an observable boolean trigger.
    /// </summary>
    /// <param name="triggerObservable">Observable that triggers refresh when true</param>
    /// <returns>IDisposable to stop the refresh subscription</returns>
    public IDisposable RefreshOnObservable(Observable<bool> triggerObservable)
    {
        return triggerObservable
            .DistinctUntilChanged()
            .Where(isActive => isActive)
            .SubscribeAwait(async (_, cancellationToken) =>
            {
                await TryRefreshUserInfoSafely(cancellationToken, "window focus");
            }, configureAwait: false);
    }

    /// <summary>
    /// Show a browser and log into Nexus Mods
    /// </summary>
    /// <param name="token"></param>
    public async Task LoginAsync(CancellationToken token = default)
    {
        JwtTokenReply? jwtToken;
        try
        {
            jwtToken = await _oauth.AuthorizeRequest(token);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("The login was cancelled");
            return;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while logging in");
            return;
        }
        
        if (jwtToken is null)
        {
            _logger.LogError("Invalid new token in Login Manager");
            return;
        }
        
        using var tx = _conn.BeginTransaction();

        var newTokenEntity = JWTToken.Create(_conn.Db, tx, jwtToken);
        if (!newTokenEntity.HasValue)
        {
            _logger.LogError("Invalid new token data");
            return;
        }

        // The user may be someone else now. A new token reuses the saved record, so nothing else notices the change.
        _cachedUserInfo.Evict();
        await tx.Commit();
        await Verify(token);
    }

    /// <summary>
    ///  Log out of Nexus Mods
    /// </summary>
    public async Task Logout()
    {
        ForgetUser();
        var tokenEntities = JWTToken.All(_conn.Db).Select(e => e.Id).ToArray();

        // Retract the entities first, so the UI updates, then excise them
        using var tx = _conn.BeginTransaction();
        foreach (var entity in tokenEntities)
            tx.Delete(entity, false);
        await tx.Commit();


        await _conn.Excise(tokenEntities);
    }

    /// <inheritdoc />
    public async Task<bool> EnsureLoggedIn(string message, CancellationToken token = default)
    {
        if (await GetIsUserLoggedInAsync(token)) return true;
        
        // TODO: Improve this to show a special dialog to inform the user they need to log in to perform the operation
        // https://github.com/Nexus-Mods/NexusMods.App/issues/2562
        _logger.LogWarning("This operation requires login: {Message}", message);
        await LoginAsync(token);
        return await GetIsUserLoggedInAsync(token);
    }
    
    
    /// <inheritdoc/>
    public void Dispose()
    {
        _verifySemaphore.Dispose();
        _observeDatomDisposable.Dispose();
        _periodicRefreshDisposable.Dispose();
    }
}
