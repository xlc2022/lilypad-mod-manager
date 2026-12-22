using System.Net;
using System.Net.Http.Headers;

namespace NexusMods.Networking.NexusWebApi;

/// <summary>
/// Sends a stream of any length. The upload may take as long as it needs, but is given up when nothing could be sent
/// for a while.
/// </summary>
internal sealed class UploadContent : HttpContent
{
    /// <summary>
    /// How long an upload may stand still, including the wait for the answer after the last byte.
    /// </summary>
    internal static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromSeconds(100);

    private readonly Stream _stream;
    private readonly Action _onProgress;

    private UploadContent(Stream stream, Action onProgress)
    {
        _stream = stream;
        _onProgress = onProgress;
    }

    /// <summary>
    /// Uploads the stream. The client must have no overall timeout.
    /// </summary>
    internal static async Task<HttpResponseMessage> PutAsync(
        HttpClient httpClient,
        Uri uri,
        Stream stream,
        string mediaType,
        TimeSpan stallTimeout,
        CancellationToken cancellationToken)
    {
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stallCts.CancelAfter(stallTimeout);

        // ReSharper disable once AccessToDisposedClosure
        using var content = new UploadContent(stream, onProgress: () => stallCts.CancelAfter(stallTimeout));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);

        try
        {
            return await httpClient.PutAsync(uri, content, stallCts.Token);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The upload stopped: nothing could be sent for {stallTimeout.TotalSeconds} seconds", e);
        }
    }

    protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) => SerializeToStreamAsync(target, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        int read;
        while ((read = await _stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            _onProgress();
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _stream.Length;
        return true;
    }
}
