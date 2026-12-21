using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.Indexing;

/// <summary>
/// A file found by <see cref="NativeFileIndexer.List"/>.
/// </summary>
/// <param name="Root">Name of the folder it was found in.</param>
/// <param name="Path">Path relative to that folder, with <c>/</c> separators.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="Modified">Last write time, UTC.</param>
[PublicAPI]
public readonly record struct IndexedFile(string Root, string Path, ulong Size, DateTimeOffset Modified);

/// <summary>
/// Result of <see cref="NativeFileIndexer.List"/>.
/// </summary>
/// <param name="Files">Every file that was found.</param>
/// <param name="Errors">Files and folders that couldn't be read. An empty path means the whole root.</param>
/// <param name="MissingRoots">Names of the roots that don't exist.</param>
[PublicAPI]
public record IndexListing(IReadOnlyList<IndexedFile> Files, IReadOnlyList<FingerprintSkippedFile> Errors, IReadOnlyList<string> MissingRoots);

/// <summary>
/// How <see cref="NativeFileIndexer.HashFiles"/> hashes.
/// </summary>
[PublicAPI]
public enum NativeHashMode
{
    /// <summary>xxHash3 of the whole file.</summary>
    Full,

    /// <summary>
    /// The app's minimal hash: xxHash3 of the first, last and middle 64 KiB plus the length, or of the whole file when
    /// it is 128 KiB or less. Same as <c>MinimalHash</c> in <c>NexusMods.Sdk</c>.
    /// </summary>
    Minimal,
}

/// <summary>
/// The disk work of a game folder rescan, done by the Rust library (<c>native/lilypad_core/src/index.rs</c>):
/// listing files with their sizes and times, and hashing many files at once.
/// </summary>
[PublicAPI]
public static class NativeFileIndexer
{
    /// <summary>
    /// Lists every file under <paramref name="roots"/>. Folders that don't exist are skipped and named in
    /// <see cref="IndexListing.MissingRoots"/>. Blocking.
    /// </summary>
    public static IndexListing List(IReadOnlyList<FingerprintRoot> roots, CancellationToken cancellationToken = default)
    {
        var request = JsonSerializer.SerializeToUtf8Bytes(new ListRequest(roots), SetupFingerprint.JsonOptions);
        var json = LilypadCore.IndexList(request, cancellationToken);
        var listing = JsonSerializer.Deserialize<NativeListing>(json, SetupFingerprint.JsonOptions)
                      ?? throw new NativeCallException("empty listing");

        var files = new IndexedFile[listing.Files.Count];
        for (var i = 0; i < files.Length; i++)
        {
            var f = listing.Files[i];
            files[i] = new IndexedFile(f.Root, f.Path, f.Size, new DateTimeOffset(f.Modified, TimeSpan.Zero));
        }

        return new IndexListing(files, listing.Errors, listing.Missing);
    }

    /// <summary>
    /// Hashes <paramref name="paths"/> (full paths) in parallel. Returns one entry per path, in the same order:
    /// the hash, or <c>null</c> when the file couldn't be read (the reason is in <paramref name="errors"/>). Blocking.
    /// </summary>
    public static ulong?[] HashFiles(
        IReadOnlyList<string> paths,
        NativeHashMode mode,
        out IReadOnlyList<string?> errors,
        Action<NativeProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0)
        {
            errors = [];
            return [];
        }

        var request = JsonSerializer.SerializeToUtf8Bytes(
            new HashRequest(paths, mode == NativeHashMode.Full ? "full" : "minimal", 0),
            SetupFingerprint.JsonOptions);
        var json = LilypadCore.HashFiles(request, progress, cancellationToken);
        var results = JsonSerializer.Deserialize<NativeHashResults>(json, SetupFingerprint.JsonOptions)
                      ?? throw new NativeCallException("empty hash results");
        if (results.Results.Count != paths.Count)
            throw new NativeCallException($"expected {paths.Count} hash results, got {results.Results.Count}");

        var hashes = new ulong?[paths.Count];
        var errorList = new string?[paths.Count];
        for (var i = 0; i < hashes.Length; i++)
        {
            var result = results.Results[i];
            hashes[i] = result.Hash is null ? null : Convert.ToUInt64(result.Hash, 16);
            errorList[i] = result.Error;
        }

        errors = errorList;
        return hashes;
    }

    /// <summary>
    /// MD5s (32 lowercase hex digits) of <paramref name="paths"/> (full paths), computed in parallel. One entry per
    /// path, in the same order; <c>null</c> when the file couldn't be read. Blocking.
    /// </summary>
    public static string?[] Md5Files(IReadOnlyList<string> paths, Action<NativeProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0) return [];

        var request = JsonSerializer.SerializeToUtf8Bytes(new HashRequest(paths, "md5", 0), SetupFingerprint.JsonOptions);
        var json = LilypadCore.HashFiles(request, progress, cancellationToken);
        var results = JsonSerializer.Deserialize<NativeHashResults>(json, SetupFingerprint.JsonOptions)
                      ?? throw new NativeCallException("empty hash results");
        if (results.Results.Count != paths.Count)
            throw new NativeCallException($"expected {paths.Count} hash results, got {results.Results.Count}");

        return results.Results.Select(result => result.Hash).ToArray();
    }

    private record ListRequest(IReadOnlyList<FingerprintRoot> Roots);

    private record NativeListing(List<NativeListedFile> Files, List<FingerprintSkippedFile> Errors, List<string> Missing);

    private record NativeListedFile(string Root, string Path, ulong Size, long Modified);

    private record HashRequest(IReadOnlyList<string> Paths, string Mode, int Threads);

    private record NativeHashResults(List<NativeHashResult> Results);

    private record NativeHashResult(string? Hash, string? Error);
}
