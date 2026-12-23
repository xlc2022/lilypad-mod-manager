using System.Net;
using FluentAssertions;
using NexusMods.Abstractions.Steam.Values;
using SteamKit2.CDN;
using Xunit;

namespace NexusMods.Networking.Steam.Tests;

public class CDNPoolTests
{
    private static readonly AppId App = AppId.From(1);
    private static readonly DepotId Depot = DepotId.From(2);

    private int _tokens;
    private TimeSpan _tokenLifetime = TimeSpan.FromHours(1);

    private CDNPool CreatePool() => new(
        _ => Task.FromResult<IReadOnlyCollection<Server>>([ContentServer("first"), ContentServer("second")]),
        (_, _, host, _) => Task.FromResult(($"{host}-{++_tokens}", DateTime.UtcNow + _tokenLifetime)));

    private static Server ContentServer(string host)
    {
        Server server = new DnsEndPoint(host, 80);
        // Only SteamKit itself can set the type
        typeof(Server).GetProperty(nameof(Server.Type))!.SetValue(server, "CDN");
        return server;
    }

    private static Task<string?> Download(CDNPool pool, CancellationToken token = default)
        => pool.Download(App, Depot, (_, authToken) => Task.FromResult(authToken), token);

    [Fact]
    public async Task FailedDownloadMovesOnToAnotherServer()
    {
        var pool = CreatePool();
        Server? failed = null;

        var act = () => pool.Download<string>(App, Depot, (server, _) =>
        {
            failed = server;
            throw new HttpRequestException("broken");
        }, CancellationToken.None);
        await act.Should().ThrowAsync<HttpRequestException>();

        var used = await pool.Download(App, Depot, (server, _) => Task.FromResult(server), CancellationToken.None);
        used.Host.Should().NotBe(failed!.Host);
    }

    [Fact]
    public async Task ServerThatDoesNotAnswerIsLeftBehind()
    {
        var pool = CreatePool();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var act = () => pool.Download(App, Depot, (_, _) => new TaskCompletionSource<string>().Task, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        (await Download(pool)).Should().Be("second-2");
    }

    [Fact]
    public async Task AuthTokenIsReusedUntilItExpires()
    {
        var pool = CreatePool();
        (await Download(pool)).Should().Be("first-1");
        (await Download(pool)).Should().Be("first-1");

        pool.ForgetAuthTokens();
        _tokenLifetime = TimeSpan.FromSeconds(-1);
        (await Download(pool)).Should().Be("first-2");
        (await Download(pool)).Should().Be("first-3");
    }
}
