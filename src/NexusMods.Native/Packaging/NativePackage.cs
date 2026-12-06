using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.Packaging;

/// <summary>
/// A file stored in a setup file: its xxHash3 and uncompressed size.
/// </summary>
[PublicAPI]
public readonly record struct PackageBlobInfo(ulong Hash, ulong Size);

/// <summary>
/// A setup file's contents, without the stored file data.
/// </summary>
/// <param name="Manifest">The manifest, as JSON text.</param>
/// <param name="Fingerprint">The same-setup fingerprint, as JSON text, if the file has one.</param>
/// <param name="Blobs">The stored files.</param>
[PublicAPI]
public record PackageContents(string Manifest, string? Fingerprint, IReadOnlyList<PackageBlobInfo> Blobs);

/// <summary>
/// The <c>.lilypad</c> setup file container, read and written by the Rust library
/// (<c>native/lilypad_core/src/package.rs</c>). The .NET side decides what goes in it; this only stores and checks it.
/// </summary>
/// <remarks>
/// A zip archive: <c>manifest.json</c>, optional <c>fingerprint.json</c>, and <c>blobs/&lt;hash&gt;</c> (zstd). Stored files
/// are checked against their hashes when written and when extracted.
/// </remarks>
[PublicAPI]
public static class NativePackage
{
    /// <summary>
    /// Writes a setup file to <paramref name="output"/>. <paramref name="blobs"/> maps each hash to a file holding its
    /// contents. The file only appears once it is complete. Blocking.
    /// </summary>
    /// <exception cref="NativeCallException">Writing failed, or a file didn't match its hash. Nothing is left behind.</exception>
    public static IReadOnlyList<PackageBlobInfo> Write(
        string output,
        string manifestJson,
        string? fingerprintJson,
        IEnumerable<(ulong Hash, string Path)> blobs,
        Action<NativeProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var request = new WriteRequest(output, manifestJson, fingerprintJson, blobs.Select(b => new BlobSource(Hex(b.Hash), b.Path)).ToArray());
        var json = LilypadCore.PackageWrite(JsonSerializer.SerializeToUtf8Bytes(request, SetupFingerprint.JsonOptions), progress, cancellationToken);
        var result = JsonSerializer.Deserialize<WriteResult>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");
        return result.Blobs.Select(ToInfo).ToArray();
    }

    /// <summary>
    /// Reads the manifest, fingerprint and list of stored files. Blocking.
    /// </summary>
    /// <exception cref="NativeCallException">The file isn't a setup file or is damaged.</exception>
    public static PackageContents Read(string path, CancellationToken cancellationToken = default)
    {
        var json = LilypadCore.PackageRead(JsonSerializer.SerializeToUtf8Bytes(new ReadRequest(path), SetupFingerprint.JsonOptions), cancellationToken);
        var contents = JsonSerializer.Deserialize<NativeContents>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");
        return new PackageContents(contents.Manifest, contents.Fingerprint, contents.Blobs.Select(ToInfo).ToArray());
    }

    /// <summary>
    /// Extracts the stored files with <paramref name="hashes"/> into <paramref name="destination"/>, each as a file
    /// named by its hash in 16 lowercase hex digits. Blocking.
    /// </summary>
    /// <exception cref="NativeCallException">A file is missing or damaged.</exception>
    public static void Extract(
        string path,
        IEnumerable<ulong> hashes,
        string destination,
        Action<NativeProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ExtractRequest(path, hashes.Select(Hex).ToArray(), destination);
        LilypadCore.PackageExtract(JsonSerializer.SerializeToUtf8Bytes(request, SetupFingerprint.JsonOptions), progress, cancellationToken);
    }

    /// <summary>
    /// The name of a stored file in an extraction folder.
    /// </summary>
    public static string Hex(ulong hash) => hash.ToString("x16");

    private static PackageBlobInfo ToInfo(StoredBlob blob) => new(Convert.ToUInt64(blob.Hash, 16), blob.Size);

    private record BlobSource(string Hash, string Path);

    private record WriteRequest(string Output, string Manifest, string? Fingerprint, IReadOnlyList<BlobSource> Blobs);

    private record StoredBlob(string Hash, ulong Size);

    private record WriteResult(List<StoredBlob> Blobs, ulong PackageSize);

    private record ReadRequest(string Path);

    private record NativeContents(string Manifest, string? Fingerprint, List<StoredBlob> Blobs);

    private record ExtractRequest(string Path, IReadOnlyList<string> Hashes, string Destination);
}
