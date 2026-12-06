using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.IO;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Tests;

/// <summary>
/// The file store reads its Nx archives with the Rust library. These tests write archives with the .NET Nx library
/// (as the app does), then check that the Rust reader returns exactly what the .NET reader returns.
/// </summary>
public class NxFileStoreNativeTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<NxFileStoreNativeTests>(helper)
{
    private NxFileStore Store => (NxFileStore)ServiceProvider.GetRequiredService<IFileStore>();

    /// <summary>
    /// Small text files (solid zstd blocks), incompressible files (stored), and files bigger than the 1 MiB chunk size,
    /// both compressible and not (chunked).
    /// </summary>
    private static List<byte[]> Contents()
    {
        var random = new Random(42);
        byte[] Noise(int length)
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            return bytes;
        }

        byte[] Text(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)('a' + (i * seed % 23))).ToArray();

        var result = new List<byte[]>();
        for (var i = 1; i <= 40; i++) result.Add(Text(i * 97, i));
        for (var i = 1; i <= 10; i++) result.Add(Noise(i * 1234));
        result.Add(Noise(3 * 1024 * 1024 + 17));
        result.Add(Text(5 * 1024 * 1024 + 3, 5));
        result.Add(Noise(1024 * 1024));
        return result;
    }

    private async Task<Dictionary<Hash, byte[]>> Backup(List<byte[]> contents)
    {
        var entries = contents.Select(bytes => new ArchivedFileEntry(new MemoryStreamFactory("", new MemoryStream(bytes)), bytes.xxHash3(), Size.FromLong(bytes.Length))).ToArray();
        await Store.BackupFiles(entries, deduplicate: false);
        return contents.ToDictionary(bytes => bytes.xxHash3());
    }

    [Fact]
    public void TheAppUsesTheRustReaderByDefault()
    {
        // The app's file system comes from AddFileSystem(), which is a FileSystem but not FileSystem.Shared.
        Store.UseNative.Should().BeTrue();
    }

    [Fact]
    public async Task RustAndDotNetReadTheSameArchives()
    {
        var files = await Backup(Contents());
        var store = Store;

        foreach (var useNative in new[] { false, true })
        {
            store.UseNative = useNative;
            var because = useNative ? "the Rust reader" : "the .NET reader";

            // Index
            foreach (var hash in files.Keys)
            {
                (await store.HaveFile(hash)).Should().BeTrue(because);
                store.TryGetLocation(hash, out _, out var entry).Should().BeTrue(because);
                entry.DecompressedSize.Should().Be((ulong)files[hash].Length, because);
            }

            // Extract to disk
            await using var folder = TemporaryFileManager.CreateFolder();
            var targets = files.Keys.Select(hash => (hash, folder.Path.Combine(hash.ToHex()))).ToArray();
            await store.ExtractFiles(targets);
            foreach (var (hash, path) in targets)
                (await path.ReadAllBytesAsync()).Should().Equal(files[hash], because);

            // Extract to memory
            var inMemory = await store.ExtractFiles(files.Keys);
            inMemory.Keys.Should().BeEquivalentTo(files.Keys);
            foreach (var (hash, bytes) in inMemory)
                bytes.Should().Equal(files[hash], because);

            // Load one
            var big = files.Keys.First(h => files[h].Length > 5 * 1024 * 1024);
            (await store.Load(big)).Should().Equal(files[big], because);
        }
    }

    [Fact]
    public async Task BothReadersBuildTheSameIndex()
    {
        var files = await Backup(Contents());
        var store = Store;

        store.UseNative = false;
        var managed = files.Keys.ToDictionary(h => h, h => { store.TryGetLocation(h, out var path, out var entry); return (path, entry); });
        store.UseNative = true;
        var native = files.Keys.ToDictionary(h => h, h => { store.TryGetLocation(h, out var path, out var entry); return (path, entry); });

        native.Should().BeEquivalentTo(managed);
    }

    [Fact]
    public async Task ADamagedArchiveIsReportedNotReturned()
    {
        var contents = new List<byte[]> { new byte[2 * 1024 * 1024] };
        new Random(3).NextBytes(contents[0]);
        var files = await Backup(contents);
        var hash = files.Keys.Single();
        var store = Store;
        store.UseNative = true;
        store.TryGetLocation(hash, out var archive, out _).Should().BeTrue();

        // Random data is stored as is: flip a byte in the middle of the first block.
        var bytes = await archive.ReadAllBytesAsync();
        bytes[4096 + 1000] ^= 0xFF;
        await archive.WriteAllBytesAsync(bytes);
        store.UseNative = true;

        var load = () => store.Load(hash);
        (await load.Should().ThrowAsync<InvalidDataException>()).WithMessage("*damaged*");

        await using var folder = TemporaryFileManager.CreateFolder();
        var extract = () => store.ExtractFiles([(hash, folder.Path.Combine("out"))]);
        await extract.Should().ThrowAsync<InvalidDataException>();
    }
}
