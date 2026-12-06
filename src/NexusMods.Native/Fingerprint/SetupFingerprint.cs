using System.Text.Json;
using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace NexusMods.Native.Fingerprint;

/// <summary>
/// A named folder to scan. Paths in the manifest are relative to it.
/// </summary>
[PublicAPI]
public record FingerprintRoot(string Name, string Path);

/// <summary>
/// A hash that is already known, so the scan doesn't have to read the file again.
/// Used only when <see cref="Size"/> and <see cref="Modified"/> match the file on disk.
/// </summary>
[PublicAPI]
public record FingerprintCacheEntry(string Root, string Path, ulong Size, DateTimeOffset Modified, ulong Hash);

/// <summary>
/// What to scan.
/// </summary>
[PublicAPI]
public record FingerprintScanRequest
{
    /// <summary>Folders to scan.</summary>
    public required IReadOnlyList<FingerprintRoot> Roots { get; init; }

    /// <summary>
    /// Glob patterns of files to leave out, matched case-insensitively against <c>&lt;root name&gt;/&lt;relative path&gt;</c>.
    /// <c>*</c> does not cross <c>/</c>; <c>**</c> does.
    /// </summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];

    /// <summary>Hashes that are already known.</summary>
    public IReadOnlyList<FingerprintCacheEntry> Cache { get; init; } = [];

    /// <summary>Number of files hashed at once; 0 picks a default.</summary>
    public int Threads { get; init; }
}

/// <summary>
/// Every file in the scanned folders, and one fingerprint over all of them.
/// </summary>
[PublicAPI]
public record FingerprintManifest
{
    /// <summary>Format version of the manifest.</summary>
    public required int FormatVersion { get; init; }

    /// <summary>xxHash3 over the sorted file list, as 16 hex digits. Equal fingerprints mean the same files.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>Number of files.</summary>
    public required ulong FileCount { get; init; }

    /// <summary>Total size of the files in bytes.</summary>
    public required ulong TotalSize { get; init; }

    /// <summary>The files, sorted by root and path.</summary>
    public required IReadOnlyList<FingerprintFile> Files { get; init; }

    /// <summary>Files that could not be read. They are not part of the fingerprint.</summary>
    public IReadOnlyList<FingerprintSkippedFile> Skipped { get; init; } = [];
}

/// <summary>A file in a manifest.</summary>
[PublicAPI]
public record FingerprintFile(string Root, string Path, ulong Size, string Hash);

/// <summary>A file that could not be read.</summary>
[PublicAPI]
public record FingerprintSkippedFile(string Root, string Path, string Reason);

/// <summary>
/// Differences between an expected manifest (for example, from a setup file) and the one found on this machine.
/// </summary>
[PublicAPI]
public record FingerprintComparison
{
    /// <summary>True when both sides have exactly the same files.</summary>
    public required bool Same { get; init; }

    /// <summary>Fingerprint of the expected side.</summary>
    public required string ExpectedFingerprint { get; init; }

    /// <summary>Fingerprint of this machine.</summary>
    public required string ActualFingerprint { get; init; }

    /// <summary>Expected files that are not on this machine.</summary>
    public required IReadOnlyList<FingerprintFile> Missing { get; init; }

    /// <summary>Files on this machine that were not expected.</summary>
    public required IReadOnlyList<FingerprintFile> Extra { get; init; }

    /// <summary>Files on both sides with different contents.</summary>
    public required IReadOnlyList<FingerprintChangedFile> Changed { get; init; }
}

/// <summary>A file present on both sides with different contents.</summary>
[PublicAPI]
public record FingerprintChangedFile(string Root, string Path, ulong ExpectedSize, string ExpectedHash, ulong ActualSize, string ActualHash);

/// <summary>
/// Same-setup fingerprint: lists every file in a game folder with its size and xxHash3, so two machines can check
/// that they run the same files. Implemented in Rust (<c>native/lilypad_core/src/fingerprint.rs</c>).
/// </summary>
[PublicAPI]
public static class SetupFingerprint
{
    /// <summary>
    /// JSON options for manifests (camelCase, the format the native library reads and writes).
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    /// <summary>
    /// Scans the folders in <paramref name="request"/>. Blocking; reads every file whose hash isn't cached.
    /// </summary>
    public static FingerprintManifest Scan(FingerprintScanRequest request, Action<NativeProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var nativeRequest = new NativeScanRequest(
            request.Roots,
            request.Exclude,
            request.Cache.Select(c => new NativeCacheEntry(c.Root, c.Path, c.Size, c.Modified.UtcTicks, c.Hash.ToString("x16"))).ToArray(),
            request.Threads);

        var json = JsonSerializer.SerializeToUtf8Bytes(nativeRequest, JsonOptions);
        var result = LilypadCore.FingerprintScan(json, progress, cancellationToken);
        return ReadManifest(result);
    }

    /// <summary>
    /// Compares an expected manifest with the actual one.
    /// </summary>
    public static FingerprintComparison Compare(FingerprintManifest expected, FingerprintManifest actual)
    {
        var result = LilypadCore.FingerprintCompare(
            JsonSerializer.SerializeToUtf8Bytes(expected, JsonOptions),
            JsonSerializer.SerializeToUtf8Bytes(actual, JsonOptions));
        return JsonSerializer.Deserialize<FingerprintComparison>(result, JsonOptions)
               ?? throw new NativeCallException("empty comparison");
    }

    /// <summary>
    /// Reads a manifest from JSON.
    /// </summary>
    public static FingerprintManifest ReadManifest(ReadOnlySpan<byte> json)
    {
        return JsonSerializer.Deserialize<FingerprintManifest>(json, JsonOptions)
               ?? throw new NativeCallException("empty manifest");
    }

    private record NativeScanRequest(
        IReadOnlyList<FingerprintRoot> Roots,
        IReadOnlyList<string> Exclude,
        IReadOnlyList<NativeCacheEntry> Cache,
        int Threads);

    private record NativeCacheEntry(
        string Root,
        string Path,
        ulong Size,
        [property: JsonPropertyName("modified")] long ModifiedUtcTicks,
        string Hash);
}
