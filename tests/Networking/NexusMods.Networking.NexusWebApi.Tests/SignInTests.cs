using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.DTOs.OAuth;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Networking.NexusWebApi.Auth;
using NexusMods.Sdk;
using NexusMods.Sdk.Jobs;
using NSubstitute;
using R3;

namespace NexusMods.Networking.NexusWebApi.Tests;

/// <summary>
/// The saved sign-in and the user it belongs to. There is one saved sign-in, so these tests can't run at the same time.
/// </summary>
public class SignInTests(IConnection connection, IJobMonitor jobMonitor, NexusApiClient apiClient) : IAsyncLifetime
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);
    private static readonly UserInfo User = new() { UserId = UserId.From(1), Name = "someone", UserRole = UserRole.Premium, AvatarUrl = null };

    public Task InitializeAsync() => DeleteSignIn();
    public Task DisposeAsync() => DeleteSignIn();

    private async Task DeleteSignIn()
    {
        using var tx = connection.BeginTransaction();
        foreach (var token in JWTToken.All(connection.Db)) tx.Delete(token.Id, recursive: false);
        await tx.Commit();
    }

    private async Task SaveSignIn(string name, bool expired)
    {
        using var tx = connection.BeginTransaction();
        JWTToken.Create(connection.Db, tx, Reply(name, expired));
        await tx.Commit();
    }

    private static JwtTokenReply Reply(string name, bool expired) => new()
    {
        AccessToken = $"access-{name}",
        RefreshToken = $"refresh-{name}",
        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (expired ? 7200 : 0),
        ExpiresIn = 3600,
    };

    private OAuth CreateOAuth(Func<Task<HttpResponseMessage>> answer)
    {
        var handler = Substitute.ForPartsOf<MockHttpMessageHandler>();
        handler.SendMock(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>()).Returns(_ => answer());
        return new OAuth(jobMonitor, NullLogger<OAuth>.Instance, new HttpClient(handler), Substitute.For<IIDGenerator>(), Substitute.For<IOSInterop>());
    }

    private static HttpResponseMessage Json(JwtTokenReply reply) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(reply)) };

    private OAuth2MessageFactory CreateFactory(OAuth oauth) => new(connection, oauth, NullLogger<OAuth2MessageFactory>.Instance);

    [Fact]
    public async Task ParallelRequestsRenewAnExpiredSignInOnce()
    {
        await SaveSignIn("old", expired: true);
        var refreshes = 0;
        var factory = CreateFactory(CreateOAuth(async () =>
        {
            Interlocked.Increment(ref refreshes);
            await Task.Delay(100);
            return Json(Reply("new", expired: false));
        }));

        var headers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(async () => await factory.GetAuthenticationHeaderValue(CancellationToken.None))));

        refreshes.Should().Be(1, "a refresh token may be accepted only once");
        headers.Should().OnlyContain(header => header!.Parameter == "access-new");
    }

    [Fact]
    public async Task LogoutWhileRenewingStaysLoggedOut()
    {
        await SaveSignIn("old", expired: true);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = CreateFactory(CreateOAuth(() =>
        {
            asked.TrySetResult();
            return answer.Task;
        }));

        var header = factory.GetAuthenticationHeaderValue(CancellationToken.None).AsTask();
        await asked.Task.WaitAsync(TestTimeout);
        await DeleteSignIn();
        answer.SetResult(Json(Reply("new", expired: false)));

        (await header.WaitAsync(TestTimeout)).Should().BeNull();
        JWTToken.TryFind(connection.Db, out _).Should().BeFalse();
    }

    [Fact]
    public async Task RefusedRenewalMeansNotSignedIn()
    {
        await SaveSignIn("old", expired: true);

        var refused = CreateFactory(CreateOAuth(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant"}""") })));
        (await refused.IsAuthenticated()).Should().BeFalse();

        var broken = CreateFactory(CreateOAuth(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway))));
        var act = async () => await broken.IsAuthenticated();
        await act.Should().ThrowAsync<HttpRequestException>("a server error says nothing about the sign-in");
    }

    [Fact]
    public async Task EveryRequestAsksForTheCurrentSignIn()
    {
        var factory = Substitute.For<IHttpMessageFactory>();
        factory.GetAuthenticationHeaderValue(Arg.Any<CancellationToken>()).Returns(new AuthenticationHeaderValue("Bearer", "first"), new AuthenticationHeaderValue("Bearer", "second"));
        var sent = new List<string?>();
        var inner = Substitute.ForPartsOf<MockHttpMessageHandler>();
        inner.SendMock(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            sent.Add(call.Arg<HttpRequestMessage>().Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var client = new HttpClient(new AuthenticationHandler(factory) { InnerHandler = inner });

        await client.GetAsync("https://api.example/");
        await client.GetAsync("https://api.example/");

        sent.Should().Equal("first", "second");
    }

    private LoginManager CreateLoginManager(IAuthenticatingMessageFactory factory)
        => new(connection, apiClient, factory, CreateOAuth(() => throw new InvalidOperationException()), NullLogger<LoginManager>.Instance);

    private IAuthenticatingMessageFactory SignedIn(Func<int, Task<UserInfo?>> verify)
    {
        var calls = 0;
        var factory = Substitute.For<IAuthenticatingMessageFactory>();
        factory.IsAuthenticated().Returns(_ => new ValueTask<bool>(JWTToken.TryFind(connection.Db, out var _)));
        factory.Verify(Arg.Any<INexusApiClient>(), Arg.Any<CancellationToken>()).Returns(_ => new ValueTask<UserInfo?>(verify(++calls)));
        return factory;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        while (!condition()) await Task.Delay(10, cts.Token);
    }

    [Fact]
    public async Task UserIsFoundLaterWhenTheFirstCheckFailed()
    {
        await SaveSignIn("saved", expired: false);
        var firstCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loginManager = CreateLoginManager(SignedIn(call =>
        {
            if (call > 1) return Task.FromResult<UserInfo?>(User);
            firstCheck.TrySetResult();
            throw new HttpRequestException("offline");
        }));
        await firstCheck.Task.WaitAsync(TestTimeout);
        loginManager.UserInfo.Should().BeNull();

        using var focus = new Subject<bool>();
        using var refresh = loginManager.RefreshOnObservable(focus);
        focus.OnNext(true);

        await WaitUntil(() => loginManager.UserInfo is not null);
    }

    [Fact]
    public async Task FailedRefreshKeepsTheKnownUser()
    {
        await SaveSignIn("saved", expired: false);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loginManager = CreateLoginManager(SignedIn(call =>
        {
            if (call == 1) return Task.FromResult<UserInfo?>(User);
            // The second try comes after the first one was dealt with
            if (call == 3) failed.TrySetResult();
            return Task.FromResult<UserInfo?>(null);
        }));
        await WaitUntil(() => loginManager.UserInfo is not null);
        var seen = new List<UserInfo?>();
        using var subscription = loginManager.UserInfoObservable.Subscribe(seen.Add);

        using var focus = new Subject<bool>();
        using var refresh = loginManager.RefreshOnObservable(focus);
        focus.OnNext(true);
        await failed.Task.WaitAsync(TestTimeout);

        loginManager.UserInfo.Should().Be(User);
        seen.Should().NotContainNulls();
    }

    [Fact]
    public async Task LogoutWhileCheckingTheUserStaysLoggedOut()
    {
        await SaveSignIn("saved", expired: false);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<UserInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loginManager = CreateLoginManager(SignedIn(_ =>
        {
            asked.TrySetResult();
            return answer.Task;
        }));
        await asked.Task.WaitAsync(TestTimeout);
        var check = loginManager.GetUserInfoAsync(CancellationToken.None).AsTask();

        await loginManager.Logout();
        answer.SetResult(User);
        await check.WaitAsync(TestTimeout);

        loginManager.UserInfo.Should().BeNull();
    }
}
