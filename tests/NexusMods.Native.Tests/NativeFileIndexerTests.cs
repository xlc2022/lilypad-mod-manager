using System.IO.Hashing;
using FluentAssertions;
using NexusMods.Hashing.xxHash3;
using NexusMods.Native.Fingerprint;
using NexusMods.Native.Indexing;
using NexusMods.Sdk.Hashes;

namespace NexusMods.Native.Tests;

public sealed class NativeFileIndexerTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("lilypad-index-");

    public void Dispose() => _root.Delete(recursive: true);

    private string Write(string relativePath, byte[] contents)
    {
        var path = Path.Combine(_root.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, contents);
        return path;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65_536)]
    [InlineData(131_072)]
    [InlineData(131_073)]
    [InlineData(196_601)]
    [InlineData(4_000_037)]
    public async Task MinimalHashMatchesDotNet(int length)
    {
        // The file hash database stores minimal hashes computed by the .NET code, so the native one must be identical.
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        var path = Write($"f{length}.bin", bytes);

        await using var stream = File.OpenRead(path);
        var expected = await MinimalHash.HashAsync<Hash, XxHash3, Xx3Hasher>(stream);

        var hashes = NativeFileIndexer.HashFiles([path], NativeHashMode.Minimal, out _);
        hashes.Single().Should().Be(expected.Value);
    }

    [Fact]
    public void FullHashMatchesDotNetAndMissingFilesGetAnError()
    {
        var a = Write("a.bin", "aaa"u8.ToArray());
        var missing = Path.Combine(_root.FullName, "missing.bin");

        var hashes = NativeFileIndexer.HashFiles([a, missing], NativeHashMode.Full, out var errors);

        hashes[0].Should().Be(XxHash3.HashToUInt64("aaa"u8));
        hashes[1].Should().BeNull();
        errors[1].Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void ListReportsSizesAndTimesLikeFileInfo()
    {
        var path = Write("x/y/z.bin", new byte[1234]);
        File.SetLastWriteTimeUtc(path, new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc).AddTicks(1234567));

        var listing = NativeFileIndexer.List([new FingerprintRoot("Game", _root.FullName)]);

        var file = listing.Files.Single();
        file.Path.Should().Be("x/y/z.bin");
        file.Size.Should().Be(1234);
        file.Modified.Should().Be(new DateTimeOffset(new FileInfo(path).LastWriteTimeUtc));
        listing.Errors.Should().BeEmpty();
    }
}
