using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Abstractions.FileExtractor;
using NexusMods.Backend.FileExtractor;
using NexusMods.Backend.FileExtractor.Extractors;
using NexusMods.FileExtractor;
using NexusMods.Paths;
using NexusMods.Sdk.IO;

namespace NexusMods.Backend.Tests.FileExtractor;

public class FailedExtractionTests : AFileExtractorTest
{
    private AbsolutePath Archive => FileSystem.GetKnownPath(KnownPath.EntryDirectory).Combine("Resources/data_zip_lzma.zip");

    [Test]
    public async Task TheErrorHasItsCause()
    {
        await using var folder = TemporaryFileManager.CreateFolder();
        var cause = new IOException("No space left on device");
        var extractor = Create(new FakeExtractor(_ => throw cause));

        var exception = await Assert.ThrowsAsync<FileExtractionException>(() => extractor.ExtractAllAsync(Archive, folder));

        await Assert.That(exception!.InnerException).IsSameReferenceAs(cause);
        await Assert.That(exception.Message).Contains(cause.Message);
    }

    [Test]
    public async Task CancellingIsNotAnExtractionError()
    {
        await using var folder = TemporaryFileManager.CreateFolder();
        using var source = new CancellationTokenSource();
        var calls = 0;
        var fake = new FakeExtractor(token =>
        {
            calls++;
            source.Cancel();
            token.ThrowIfCancellationRequested();
        });

        await Assert.ThrowsAsync<OperationCanceledException>(() => Create(fake, fake).ExtractAllAsync(Archive, folder, source.Token));
        await Assert.That(calls).IsEqualTo(1);
    }

    private static Backend.FileExtractor.FileExtractor Create(params IExtractor[] extractors) =>
        new(NullLogger<Backend.FileExtractor.FileExtractor>.Instance, extractors);

    private class FakeExtractor(Action<CancellationToken> extract) : IExtractor
    {
        public FileType[] SupportedSignatures => [FileType.ZIP];
        public Extension[] SupportedExtensions => [new(".zip")];
        public Priority DeterminePriority(IEnumerable<FileType> signatures) => Priority.Normal;

        public Task ExtractAllAsync(IStreamFactory source, AbsolutePath destination, CancellationToken cancellationToken = default)
        {
            extract(cancellationToken);
            return Task.CompletedTask;
        }
    }
}
