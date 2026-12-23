using System.Net;
using FluentAssertions;
using NSubstitute;

namespace NexusMods.Networking.NexusWebApi.Tests;

public class UploadContentTests
{
    private static readonly Uri UploadUri = new("https://upload.example/archive");

    private static HttpClient CreateClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
    {
        var handler = Substitute.ForPartsOf<MockHttpMessageHandler>();
        handler.SendMock(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>())
            .Returns(call => answer(call.Arg<HttpRequestMessage>(), call.Arg<CancellationToken>()));
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    [Fact]
    public async Task SlowUploadTakesAsLongAsItNeeds()
    {
        var stallTimeout = TimeSpan.FromSeconds(1.5);
        var received = new MemoryStream();
        var client = CreateClient(async (request, cancellationToken) =>
        {
            await request.Content!.CopyToAsync(received, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        // Ten parts of 200 ms: longer than the timeout in total, but it never stands still
        await using var stream = new SlowStream(new byte[10 * 1024], partSize: 1024, delay: TimeSpan.FromMilliseconds(200));
        using var response = await UploadContent.PutAsync(client, UploadUri, stream, "application/octet-stream", stallTimeout, CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        received.Length.Should().Be(10 * 1024);
    }

    [Fact]
    public async Task UploadThatStandsStillTimesOut()
    {
        var client = CreateClient(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        });

        var act = () => UploadContent.PutAsync(client, UploadUri, new MemoryStream([1]), "application/octet-stream", TimeSpan.FromMilliseconds(100), CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
    }

    private sealed class SlowStream(byte[] data, int partSize, TimeSpan delay) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);
            return Read(buffer.Span[..Math.Min(partSize, buffer.Length)]);
        }
    }
}
