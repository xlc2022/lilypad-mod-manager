using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Hashing.xxHash3;
using NexusMods.Hashing.xxHash3.Paths;
using NexusMods.Paths;
using NexusMods.Sdk.Jobs;

namespace NexusMods.Networking.HttpDownloader.Tests;

public class HttpDownloadJobWorkerTests
{
    private readonly TemporaryFileManager _temporaryFileManager;
    private readonly IServiceProvider _serviceProvider;

    public HttpDownloadJobWorkerTests(IServiceProvider serviceProvider)
    {
        _temporaryFileManager = serviceProvider.GetRequiredService<TemporaryFileManager>();
        _serviceProvider = serviceProvider;
    }

    [Fact]
    [Trait("RequiresNetworking", "True")]
    public async Task Test_NexusModsCDN100MFile()
    {
        const string url = "https://paris.nexus-cdn.com/100M";

        await using var outputPath = _temporaryFileManager.CreateFile();
        _ = await HttpDownloadJob.Create(_serviceProvider, new Uri(url), new Uri(url), outputPath.Path);;

        outputPath.Path.FileExists.Should().BeTrue();
        outputPath.Path.FileInfo.Size.Should().Be(Size.MB * 100);

        var hash = await outputPath.Path.XxHash3Async();
        hash.Should().Be(Hash.From(0x2330001AD4114867));
    }

    /// <summary>
    /// The connection breaks halfway and the server can't continue a download: the file must be downloaded again from
    /// the start, not written after the part that was already there.
    /// </summary>
    [Fact]
    public async Task RetryFromServerWithoutRangeSupportGivesTheWholeFile()
    {
        var contents = new byte[256 * 1024];
        new Random(1).NextBytes(contents);
        var requests = 0;

        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var serve = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await server.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                var isHead = (await reader.ReadLineAsync())!.StartsWith("HEAD");
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }

                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {contents.Length}\r\nConnection: close\r\n\r\n"));
                if (isHead) continue;
                await stream.WriteAsync(contents.AsMemory(0, requests++ == 0 ? 100_000 : contents.Length));
            }
        });

        var uri = new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/file");
        await using var outputPath = _temporaryFileManager.CreateFile();
        _ = await HttpDownloadJob.Create(_serviceProvider, uri, uri, outputPath.Path);

        requests.Should().Be(2);
        (await outputPath.Path.ReadAllBytesAsync()).Should().Equal(contents);
        server.Stop();
        await serve.ContinueWith(static _ => { });
    }

    /// <summary>
    /// The server stops sending in the middle of the file but keeps the connection open: the download continues on a
    /// new connection.
    /// </summary>
    [Fact]
    public async Task ServerThatStopsSendingDoesNotStallTheDownload()
    {
        var contents = new byte[256 * 1024];
        new Random(1).NextBytes(contents);
        var requests = 0;

        using var stopped = new CancellationTokenSource();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var serve = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await server.AcceptTcpClientAsync(stopped.Token);
                await using var stream = client.GetStream();
                if (!await AnswerHeaders(stream, contents.Length)) continue;
                if (requests++ == 0)
                {
                    await stream.WriteAsync(contents.AsMemory(0, 100_000));
                    // Until the download gives this connection up
                    _ = await stream.ReadAsync(new byte[1], stopped.Token);
                    continue;
                }

                await stream.WriteAsync(contents);
            }
        });

        await using var outputPath = _temporaryFileManager.CreateFile();
        await Download(server, new HttpClient(), outputPath.Path, stallTimeout: TimeSpan.FromSeconds(1)).WaitAsync(TimeSpan.FromSeconds(60));

        requests.Should().Be(2);
        (await outputPath.Path.ReadAllBytesAsync()).Should().Equal(contents);
        await stopped.CancelAsync();
        await serve.ContinueWith(static _ => { });
    }

    /// <summary>
    /// The HTTP client gives up on a request on its own, which looks like a cancellation but isn't the user's.
    /// </summary>
    [Fact]
    public async Task TimeoutOfTheClientIsRetried()
    {
        var contents = new byte[1024];
        new Random(1).NextBytes(contents);
        var connections = 0;

        using var stopped = new CancellationTokenSource();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var serve = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await server.AcceptTcpClientAsync(stopped.Token);
                await using var stream = client.GetStream();
                if (connections++ == 0)
                {
                    // Never answers; ends when the client hangs up
                    while (await stream.ReadAsync(new byte[1024], stopped.Token) > 0) { }
                    continue;
                }

                if (await AnswerHeaders(stream, contents.Length)) await stream.WriteAsync(contents);
            }
        });

        await using var outputPath = _temporaryFileManager.CreateFile();
        await Download(server, new HttpClient { Timeout = TimeSpan.FromSeconds(1) }, outputPath.Path, stallTimeout: TimeSpan.FromSeconds(30)).WaitAsync(TimeSpan.FromSeconds(60));

        connections.Should().BeGreaterThan(1);
        (await outputPath.Path.ReadAllBytesAsync()).Should().Equal(contents);
        await stopped.CancelAsync();
        await serve.ContinueWith(static _ => { });
    }

    /// <summary>
    /// Reads a request and answers its headers. Returns whether the file has to follow.
    /// </summary>
    private static async Task<bool> AnswerHeaders(Stream stream, int length)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        var isHead = (await reader.ReadLineAsync())!.StartsWith("HEAD");
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }

        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {length}\r\nConnection: close\r\n\r\n"));
        return !isHead;
    }

    private async Task Download(TcpListener server, HttpClient client, AbsolutePath destination, TimeSpan stallTimeout)
    {
        var uri = new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/file");
        var job = new HttpDownloadJob
        {
            Logger = _serviceProvider.GetRequiredService<ILogger<HttpDownloadJob>>(),
            Client = client,
            Uri = uri,
            DownloadPageUri = uri,
            Destination = destination,
            StallTimeout = stallTimeout,
        };
        _ = await _serviceProvider.GetRequiredService<IJobMonitor>().Begin<HttpDownloadJob, AbsolutePath>(job);
    }
}
