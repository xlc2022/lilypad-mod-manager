using System.Runtime.InteropServices;
using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.FileStore;

/// <summary>
/// The file store doesn't have a file.
/// </summary>
[PublicAPI]
public sealed class FileNotStoredException(ulong hash) : Exception($"The file store doesn't have file {hash:X16}")
{
    /// <summary>xxHash3 of the file.</summary>
    public ulong Hash { get; } = hash;
}

/// <summary>
/// An archive of the file store that couldn't be read or cleaned up. It is left as it is.
/// </summary>
[PublicAPI]
public record StoreArchiveProblem(string Path, string Error);

/// <summary>
/// Which archive a stored file is in, and the size of the file.
/// </summary>
[PublicAPI]
public record StoredFileLocation(string Archive, ulong Size);

/// <summary>
/// What <see cref="NativeFileStore.Collect"/> did.
/// </summary>
/// <param name="ArchivesDeleted">Archives without any used file, deleted.</param>
/// <param name="ArchivesRepacked">Archives replaced with a smaller one.</param>
/// <param name="FilesRemoved">Files removed from the store.</param>
/// <param name="Problems">Archives that couldn't be read or cleaned up.</param>
[PublicAPI]
public record StoreCleanupResult(ulong ArchivesDeleted, ulong ArchivesRepacked, ulong FilesRemoved, IReadOnlyList<StoreArchiveProblem> Problems);

/// <summary>
/// The app's file store in the Rust library (<c>native/lilypad_core/src/file_store.rs</c>): files kept by the xxHash3
/// of their contents in Nx archives. Paths are plain paths on this machine's disk.
/// </summary>
/// <remarks>
/// Safe to use from any thread. Calls block; run the long ones on a worker thread.
/// </remarks>
[PublicAPI]
public sealed unsafe class NativeFileStore : SafeHandle
{
    private NativeFileStore(LpFileStore* store) : base(IntPtr.Zero, ownsHandle: true) => SetHandle((nint)store);

    /// <inheritdoc />
    public override bool IsInvalid => handle == IntPtr.Zero;

    /// <inheritdoc />
    protected override bool ReleaseHandle()
    {
        NativeMethods.lp_store_close((LpFileStore*)handle);
        return true;
    }

    /// <summary>
    /// Opens the store in <paramref name="folders"/>, creating them if needed. New archives go into the first one.
    /// </summary>
    /// <param name="folders">The folders with the archives.</param>
    /// <param name="problems">Archives that couldn't be read. Their files are not in the store.</param>
    /// <exception cref="NativeCallException">A folder couldn't be read or created.</exception>
    public static NativeFileStore Open(IReadOnlyList<string> folders, out IReadOnlyList<StoreArchiveProblem> problems)
    {
        LpFileStore* store = null;
        LpBuffer output;
        int code;
        var json = JsonSerializer.SerializeToUtf8Bytes(folders, SetupFingerprint.JsonOptions);
        fixed (byte* request = json)
            code = NativeMethods.lp_store_open(request, (nuint)json.Length, &store, &output);

        problems = LilypadCore.TakeResult(code, output, CancellationToken.None, ReadJson<StoreArchiveProblem[]>);
        return new NativeFileStore(store);
    }

    /// <summary>
    /// Looks for archives that were added, changed or removed by something else than this instance.
    /// </summary>
    /// <returns>Archives that couldn't be read.</returns>
    public IReadOnlyList<StoreArchiveProblem> Reload()
    {
        using var store = new Use(this);
        LpBuffer output;
        var code = NativeMethods.lp_store_reload(store.Pointer, &output);
        return LilypadCore.TakeResult(code, output, CancellationToken.None, ReadJson<StoreArchiveProblem[]>);
    }

    /// <summary>
    /// Whether the store has a file.
    /// </summary>
    public bool Have(ulong hash)
    {
        using var store = new Use(this);
        return NativeMethods.lp_store_have(store.Pointer, hash) != 0;
    }

    /// <summary>
    /// Which archive a file is in.
    /// </summary>
    /// <exception cref="FileNotStoredException">The store doesn't have the file.</exception>
    public StoredFileLocation Locate(ulong hash)
    {
        using var store = new Use(this);
        LpBuffer output;
        var code = NativeMethods.lp_store_locate(store.Pointer, hash, &output);
        return LilypadCore.TakeResult(code, output, CancellationToken.None, ReadJson<StoredFileLocation>);
    }

    /// <summary>
    /// Stores files, all or none, each checked against its hash.
    /// </summary>
    /// <param name="files">The hash of each file and where to read it.</param>
    /// <param name="deduplicate">Leave out files the store already has.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="NativeCallException">A file couldn't be read or doesn't match its hash.</exception>
    public void Add(IEnumerable<(ulong Hash, string Source)> files, bool deduplicate, CancellationToken cancellationToken = default)
    {
        using var store = new Use(this);
        var pointer = store.Pointer;
        var json = JsonSerializer.SerializeToUtf8Bytes(new AddRequest(ToJson(files), deduplicate), SetupFingerprint.JsonOptions);
        fixed (byte* request = json)
        {
            var start = request;
            var length = (nuint)json.Length;
            LilypadCore.Run((cancel, _, _, output) => NativeMethods.lp_store_add(pointer, start, length, cancel, output), null, cancellationToken, LilypadCore.ToArray);
        }
    }

    /// <summary>
    /// Writes stored files to disk, creating their folders. Nothing is written if the store misses one of them, and a
    /// file that turns out to be damaged is not left on disk.
    /// </summary>
    /// <param name="files">The hash of each file and where to write it.</param>
    /// <param name="progress">Counts files, from worker threads.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="FileNotStoredException">The store doesn't have a file.</exception>
    /// <exception cref="NativeCallException">A file is damaged or couldn't be written.</exception>
    public void Extract(IEnumerable<(ulong Hash, string Destination)> files, Action<NativeProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        using var store = new Use(this);
        var pointer = store.Pointer;
        var json = JsonSerializer.SerializeToUtf8Bytes(ToJson(files), SetupFingerprint.JsonOptions);
        fixed (byte* request = json)
        {
            var start = request;
            var length = (nuint)json.Length;
            LilypadCore.Run(
                (cancel, onProgress, context, output) => NativeMethods.lp_store_extract(pointer, start, length, cancel, onProgress, context, output),
                progress,
                cancellationToken,
                LilypadCore.ToArray);
        }
    }

    /// <summary>
    /// Reads stored files into memory, in the order asked, each checked against its hash.
    /// </summary>
    /// <exception cref="FileNotStoredException">The store doesn't have a file.</exception>
    /// <exception cref="NativeCallException">A file is damaged.</exception>
    public byte[][] Read(ReadOnlySpan<ulong> hashes, CancellationToken cancellationToken = default)
    {
        using var store = new Use(this);
        var pointer = store.Pointer;
        fixed (ulong* wanted = hashes)
        {
            var start = wanted;
            var count = hashes.Length;
            return LilypadCore.Run(
                (cancel, _, _, output) => NativeMethods.lp_store_read(pointer, start, (nuint)count, cancel, output),
                null,
                cancellationToken,
                (output, _) =>
                {
                    // Each file is its size followed by its contents
                    var files = new byte[count][];
                    for (var i = 0; i < count; i++)
                    {
                        var size = checked((int)Marshal.ReadInt64((nint)output));
                        files[i] = new ReadOnlySpan<byte>(output + sizeof(ulong), size).ToArray();
                        output += sizeof(ulong) + size;
                    }

                    return files;
                });
        }
    }

    /// <summary>
    /// Opens a stored file for reading at any position. It stays readable when the file is removed from the store.
    /// </summary>
    /// <exception cref="FileNotStoredException">The store doesn't have the file.</exception>
    public Stream OpenRead(ulong hash)
    {
        using var store = new Use(this);
        LpFileStream* stream = null;
        ulong size;
        LpBuffer output;
        var code = NativeMethods.lp_store_stream_open(store.Pointer, hash, &stream, &size, &output);
        LilypadCore.TakeResult(code, output, CancellationToken.None, LilypadCore.ToArray);
        return new StoredFileStream(stream, checked((long)size));
    }

    /// <summary>
    /// Deletes every stored file that isn't in <paramref name="used"/>. Waits for running calls, and other calls wait
    /// for it.
    /// </summary>
    public StoreCleanupResult Collect(ReadOnlySpan<ulong> used)
    {
        using var store = new Use(this);
        LpBuffer output;
        int code;
        fixed (ulong* hashes = used)
            code = NativeMethods.lp_store_collect(store.Pointer, hashes, (nuint)used.Length, &output);
        return LilypadCore.TakeResult(code, output, CancellationToken.None, ReadJson<StoreCleanupResult>);
    }

    /// <summary>
    /// Keeps the store open during a call.
    /// </summary>
    internal readonly ref struct Use
    {
        private readonly NativeFileStore _store;

        public Use(NativeFileStore store)
        {
            var added = false;
            store.DangerousAddRef(ref added);
            _store = store;
        }

        public LpFileStore* Pointer => (LpFileStore*)_store.handle;

        public void Dispose() => _store.DangerousRelease();
    }

    internal static T ReadJson<T>(byte* output, nuint length) =>
        JsonSerializer.Deserialize<T>(new ReadOnlySpan<byte>(output, checked((int)length)), SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");

    /// <summary>
    /// Files as <c>[hash, path]</c>, which is what the Rust side reads.
    /// </summary>
    private static object[][] ToJson(IEnumerable<(ulong Hash, string Path)> files) => files.Select(file => new object[] { file.Hash, file.Path }).ToArray();

    private record AddRequest(object[][] Files, bool Deduplicate);
}
