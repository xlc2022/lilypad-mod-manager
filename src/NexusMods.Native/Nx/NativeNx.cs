using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.Nx;

/// <summary>
/// A file stored in an Nx archive: the same fields as <c>NexusMods.Archives.Nx</c>'s <c>FileEntry</c>.
/// </summary>
[PublicAPI]
public readonly record struct NxEntryInfo(ulong Hash, ulong DecompressedSize, int DecompressedBlockOffset, int FilePathIndex, int FirstBlockIndex);

/// <summary>
/// An archive's table of contents.
/// </summary>
/// <param name="Path">The archive.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Modified">Its last write time, UTC.</param>
/// <param name="Entries">The files in it.</param>
[PublicAPI]
public record NxArchiveIndex(string Path, ulong Size, DateTimeOffset Modified, IReadOnlyList<NxEntryInfo> Entries);

/// <summary>
/// An archive that couldn't be read.
/// </summary>
[PublicAPI]
public record NxIndexFailure(string Path, string Error);

/// <summary>
/// Result of <see cref="NativeNx.Index"/>.
/// </summary>
[PublicAPI]
public record NxIndexResult(IReadOnlyList<NxArchiveIndex> Archives, IReadOnlyList<NxIndexFailure> Errors);

/// <summary>
/// Reads Nx archives (the app's file store) with the Rust library (<c>native/lilypad_core/src/nx.rs</c>).
/// Every file read is checked against the hash the archive stores for it.
/// </summary>
[PublicAPI]
public static class NativeNx
{
    /// <summary>
    /// Reads the tables of contents of <paramref name="archives"/>, in parallel. Archives that can't be read are
    /// listed in <see cref="NxIndexResult.Errors"/>.
    /// </summary>
    /// <exception cref="NativeCallException">The native call failed.</exception>
    public static NxIndexResult Index(IEnumerable<string> archives, CancellationToken cancellationToken = default)
    {
        var request = new IndexRequest(archives.ToArray());
        var json = LilypadCore.NxIndex(JsonSerializer.SerializeToUtf8Bytes(request, SetupFingerprint.JsonOptions), cancellationToken);
        var result = JsonSerializer.Deserialize<NativeIndexResult>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");
        return new NxIndexResult(
            result.Archives.Select(a => new NxArchiveIndex(
                a.Path,
                a.Size,
                new DateTimeOffset(a.Modified, TimeSpan.Zero),
                a.Entries.Select(e => new NxEntryInfo(e.Hash, e.DecompressedSize, (int)e.DecompressedBlockOffset, (int)e.FilePathIndex, (int)e.FirstBlockIndex)).ToArray())).ToArray(),
            result.Errors);
    }

    /// <summary>
    /// Extracts files from <paramref name="archive"/> to disk. Each destination's folder must exist.
    /// </summary>
    /// <exception cref="NativeCallException">A file is missing from the archive, is damaged, or couldn't be written.</exception>
    public static void Extract(
        string archive,
        IEnumerable<(ulong Hash, string Destination)> files,
        Action<NativeProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ExtractRequest(archive, files.Select(f => new ExtractTarget(f.Hash.ToString("x16"), f.Destination)).ToArray());
        LilypadCore.NxExtract(JsonSerializer.SerializeToUtf8Bytes(request, SetupFingerprint.JsonOptions), progress, cancellationToken);
    }

    /// <summary>
    /// Reads files from <paramref name="archive"/> into memory, in the order given.
    /// </summary>
    /// <exception cref="NativeCallException">A file is missing from the archive or is damaged.</exception>
    public static byte[][] Read(string archive, IReadOnlyList<(ulong Hash, ulong Size)> files, CancellationToken cancellationToken = default)
    {
        var request = new ReadRequest(archive, files.Select(f => f.Hash.ToString("x16")).ToArray());
        var bytes = LilypadCore.NxRead(JsonSerializer.SerializeToUtf8Bytes(request, SetupFingerprint.JsonOptions), cancellationToken);

        var expected = files.Aggregate(0UL, (sum, f) => sum + f.Size);
        if ((ulong)bytes.LongLength != expected) throw new NativeCallException($"expected {expected} bytes from {archive} but got {bytes.LongLength}");

        var result = new byte[files.Count][];
        var offset = 0L;
        for (var i = 0; i < files.Count; i++)
        {
            var size = (long)files[i].Size;
            result[i] = bytes.AsSpan((int)offset, (int)size).ToArray();
            offset += size;
        }

        return result;
    }

    /// <summary>
    /// Writes an archive to <paramref name="output"/> holding <paramref name="files"/>, with the .NET packer's
    /// default settings. Every file is checked against its hash; on failure nothing is left behind.
    /// </summary>
    /// <param name="output">The archive to create.</param>
    /// <param name="files">Each file's hash, where to read it, and the name to store.</param>
    /// <param name="progress">Progress, called from worker threads.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="NativeCallException">A file couldn't be read, doesn't match its hash, or the archive couldn't be written.</exception>
    public static void Write(
        string output,
        IEnumerable<(ulong Hash, string Source, string Name)> files,
        Action<NativeProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var request = new WriteRequest(output, files.Select(f => new WriteFile(f.Hash.ToString("x16"), f.Source, f.Name)).ToArray());
        LilypadCore.NxWrite(JsonSerializer.SerializeToUtf8Bytes(request, SetupFingerprint.JsonOptions), progress, cancellationToken);
    }

    private record WriteFile(string Hash, string Source, string Name);

    private record WriteRequest(string Output, IReadOnlyList<WriteFile> Files);

    private record IndexRequest(IReadOnlyList<string> Archives);

    private record NativeEntry(ulong Hash, ulong DecompressedSize, uint DecompressedBlockOffset, uint FilePathIndex, uint FirstBlockIndex);

    private record NativeArchive(string Path, ulong Size, long Modified, List<NativeEntry> Entries);

    private record NativeIndexResult(List<NativeArchive> Archives, List<NxIndexFailure> Errors);

    private record ExtractTarget(string Hash, string Destination);

    private record ExtractRequest(string Archive, IReadOnlyList<ExtractTarget> Files);

    private record ReadRequest(string Archive, IReadOnlyList<string> Hashes);
}
