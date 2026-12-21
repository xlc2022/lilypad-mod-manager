using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Hashing.xxHash3;
using NexusMods.Hashing.xxHash3.Paths;
using NexusMods.Paths;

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
}
