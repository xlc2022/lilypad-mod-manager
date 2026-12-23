using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Steam;
using SteamKit2;
using SteamKit2.Discovery;
using Xunit;

namespace NexusMods.Networking.Steam.Tests;

/// <summary>
/// The connection to Steam, against a server on this machine that isn't Steam.
/// </summary>
public class SessionTests(IServiceProvider serviceProvider)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    private Session CreateSession(TcpListener server, TimeSpan answerTimeout) => new(
        serviceProvider.GetRequiredService<ILogger<Session>>(),
        serviceProvider.GetRequiredService<IAuthInterventionHandler>(),
        serviceProvider.GetRequiredService<SteamAccount>(),
        configurator =>
        {
            var servers = new MemoryServerListProvider();
            servers.UpdateServerListAsync([ServerRecord.CreateSocketServer((IPEndPoint)server.LocalEndpoint)]).GetAwaiter().GetResult();
            configurator.WithDirectoryFetch(false).WithProtocolTypes(ProtocolTypes.Tcp).WithServerListProvider(servers);
        })
    {
        AnswerTimeout = answerTimeout,
    };

    [Fact]
    public async Task LostConnectionIsReportedAndTheNextRequestConnectsAgain()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var connections = 0;
        var serve = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await server.AcceptTcpClientAsync();
                Interlocked.Increment(ref connections);
            }
        });
        using var session = CreateSession(server, answerTimeout: TimeSpan.FromMinutes(5));

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var act = () => session.Connect(CancellationToken.None).WaitAsync(TestTimeout);
            (await act.Should().ThrowAsync<SteamAccountException>()).WithMessage("*connection*");
            connections.Should().Be(attempt);
        }

        server.Stop();
        await serve.ContinueWith(static _ => { });
    }

    [Fact]
    public async Task ServerThatNeverAnswersIsGivenUp()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var session = CreateSession(server, answerTimeout: TimeSpan.FromSeconds(1));

        var act = () => Task.WhenAll(session.Connect(CancellationToken.None), session.Connect(CancellationToken.None)).WaitAsync(TestTimeout);

        (await act.Should().ThrowAsync<SteamAccountException>()).WithMessage("*didn't answer in time*");
    }

    [Fact]
    public async Task CancelledConnectIsACancellation()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var session = CreateSession(server, answerTimeout: TimeSpan.FromMinutes(5));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var act = () => session.Connect(cts.Token).WaitAsync(TestTimeout);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void EverySessionHasItsOwnLoginId()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var first = CreateSession(server, TestTimeout);
        using var second = CreateSession(server, TestTimeout);

        var loginId = first.CreateLogOnDetails("someone", "token").LoginID;

        loginId.Should().NotBeNull("the default is the same for the Steam client on this machine");
        first.CreateLogOnDetails("someone", "token").LoginID.Should().Be(loginId, "logging on again replaces the session's own earlier log on");
        second.CreateLogOnDetails("someone", "token").LoginID.Should().NotBe(loginId);
    }
}
