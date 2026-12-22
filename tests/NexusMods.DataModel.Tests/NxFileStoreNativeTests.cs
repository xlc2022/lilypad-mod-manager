using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Games.TestFramework;
using NexusMods.Archives.Nx.FileProviders;
using NexusMods.Archives.Nx.Headers;
using NexusMods.Archives.Nx.Packing;
using NexusMods.Archives.Nx.Packing.Unpack;
using NexusMods.Archives.Nx.Structs;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk.Settings;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.IO;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Tests;

/// <summary>
/// The file store reads and writes its Nx archives with the Rust library. These tests write archives with the Rust
/// writer and with the .NET Nx library (which wrote every archive already on users' machines), and check that the
/// store returns exactly the same bytes for both.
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

    /// <summary>
    /// Stores <paramref name="contents"/> through the file store (Rust writer), half from memory and half from files
    /// on disk.
    /// </summary>
    private async Task<Dictionary<Hash, byte[]>> Backup(List<byte[]> contents)
    {
        await using var folder = TemporaryFileManager.CreateFolder();
        var entries = new List<ArchivedFileEntry>();
        for (var i = 0; i < contents.Count; i++)
        {
            var bytes = contents[i];
            IStreamFactory source;
            if (i % 2 == 0)
            {
                source = new MemoryStreamFactory("", new MemoryStream(bytes));
            }
            else
            {
                var path = folder.Path.Combine($"file{i}");
                await path.WriteAllBytesAsync(bytes);
                source = new NativeFileStreamFactory(path);
            }

            entries.Add(new ArchivedFileEntry(source, bytes.xxHash3(), Size.FromLong(bytes.Length)));
        }

        await Store.BackupFiles(entries, deduplicate: false);
        return contents.ToDictionary(bytes => bytes.xxHash3());
    }

    private AbsolutePath ArchiveFolder => ServiceProvider.GetRequiredService<ISettingsManager>()
        .Get<DataModelSettings>().ArchiveLocations.First().ToPath(FileSystem);

    /// <summary>
    /// Writes <paramref name="contents"/> as one archive with the .NET Nx library, the way older versions of the app
    /// did, and makes the store read it.
    /// </summary>
    private Dictionary<Hash, byte[]> WriteWithDotNet(List<byte[]> contents)
    {
        var builder = new NxPackerBuilder();
        foreach (var bytes in contents)
            builder.AddFile(new MemoryStream(bytes), new AddFileParams { RelativePath = bytes.xxHash3().ToHex() });

        var archive = ArchiveFolder.Combine(Guid.NewGuid() + ".nx");
        using (var output = archive.Create())
        {
            builder.WithOutput(output);
            builder.Build();
        }

        Store.Reload();
        return contents.ToDictionary(bytes => bytes.xxHash3());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheStoreReadsArchivesFromBothWriters(bool rustWriter)
    {
        var files = rustWriter ? await Backup(Contents()) : WriteWithDotNet(Contents());
        var store = Store;

        // Index
        foreach (var hash in files.Keys)
        {
            (await store.HaveFile(hash)).Should().BeTrue();
            store.TryGetLocation(hash, out _, out var size).Should().BeTrue();
            size.Should().Be(Size.FromLong(files[hash].Length));
        }

        // Extract to disk
        await using var folder = TemporaryFileManager.CreateFolder();
        var targets = files.Keys.Select(hash => (hash, folder.Path.Combine(hash.ToHex()))).ToArray();
        await store.ExtractFiles(targets);
        foreach (var (hash, path) in targets)
            (await path.ReadAllBytesAsync()).Should().Equal(files[hash]);

        // Extract to memory
        var inMemory = await store.ExtractFiles(files.Keys);
        inMemory.Keys.Should().BeEquivalentTo(files.Keys);
        foreach (var (hash, bytes) in inMemory)
            bytes.Should().Equal(files[hash]);

        // Load one
        var big = files.Keys.First(h => files[h].Length > 5 * 1024 * 1024);
        (await store.Load(big)).Should().Equal(files[big]);

        // Streams, read whole and from the middle
        foreach (var hash in files.Keys)
        {
            await using var stream = await store.GetFileStream(hash);
            var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            buffer.ToArray().Should().Equal(files[hash]);

            var middle = files[hash].Length / 2;
            stream.Position = middle;
            var part = new byte[Math.Min(100, files[hash].Length - middle)];
            await stream.ReadExactlyAsync(part);
            part.Should().Equal(files[hash].Skip(middle).Take(part.Length));
        }
    }

    [Fact]
    public async Task TheRustWriterRefusesFilesThatDontMatchTheirHash()
    {
        var bytes = "not what the hash says"u8.ToArray();
        var entry = new ArchivedFileEntry(new MemoryStreamFactory("", new MemoryStream(bytes)), Hash.From(42), Size.FromLong(bytes.Length));
        var act = () => Store.BackupFiles([entry], deduplicate: false);
        await act.Should().ThrowAsync<InvalidDataException>();
        (await Store.HaveFile(Hash.From(42))).Should().BeFalse();
    }

    [Fact]
    public async Task TheIndexMatchesTheDotNetHeaderParser()
    {
        var files = WriteWithDotNet(Contents());
        files = files.Concat(await Backup([new byte[] { 1, 2, 3 }, new byte[3 * 1024 * 1024]])).ToDictionary();
        var store = Store;

        foreach (var hash in files.Keys)
        {
            store.TryGetLocation(hash, out var archive, out var size).Should().BeTrue();
            using var stream = archive.Read();
            var header = HeaderParser.ParseHeader(new FromStreamProvider(stream));
            Size.From(header.Entries.Single(e => e.Hash == hash.Value).DecompressedSize).Should().Be(size);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleaningUpKeepsTheUsedFilesReadable(bool rustWriter)
    {
        var files = rustWriter ? await Backup(Contents()) : WriteWithDotNet(Contents());
        var store = Store;
        var kept = files.Keys.Where((_, i) => i % 3 != 0).ToHashSet();

        store.Collect(kept);

        foreach (var hash in files.Keys)
            (await store.HaveFile(hash)).Should().Be(kept.Contains(hash));
        foreach (var (hash, bytes) in await store.ExtractFiles(kept))
            bytes.Should().Equal(files[hash]);

        // The .NET library reads the smaller archive too
        store.TryGetLocation(kept.First(), out var archive, out _).Should().BeTrue();
        await using var folder = TemporaryFileManager.CreateFolder();
        await using (var stream = archive.Read())
        {
            var unpacker = new NxUnpacker(new FromStreamProvider(stream));
            var outputs = unpacker.MakeArrayOutputProviders(unpacker.GetFileEntriesRaw());
            unpacker.ExtractFiles(outputs, new UnpackerSettings());
            outputs.Should().HaveCount(kept.Count);
            foreach (var output in outputs)
                output.Data.Should().Equal(files[output.Data.xxHash3()]);
        }
    }

    [Fact]
    public async Task ADamagedArchiveIsReportedNotReturned()
    {
        var contents = new List<byte[]> { new byte[2 * 1024 * 1024] };
        new Random(3).NextBytes(contents[0]);
        var files = await Backup(contents);
        var hash = files.Keys.Single();
        var store = Store;
        store.TryGetLocation(hash, out var archive, out _).Should().BeTrue();

        // Random data is stored as is: flip a byte in the middle of the first block.
        var bytes = await archive.ReadAllBytesAsync();
        bytes[4096 + 1000] ^= 0xFF;
        await archive.WriteAllBytesAsync(bytes);
        store.Reload();

        var load = () => store.Load(hash);
        (await load.Should().ThrowAsync<InvalidDataException>()).WithMessage("*damaged*");

        await using var folder = TemporaryFileManager.CreateFolder();
        var extract = () => store.ExtractFiles([(hash, folder.Path.Combine("out"))]);
        await extract.Should().ThrowAsync<InvalidDataException>();
        folder.Path.Combine("out").FileExists.Should().BeFalse("a damaged file is never left on disk");
    }
}
