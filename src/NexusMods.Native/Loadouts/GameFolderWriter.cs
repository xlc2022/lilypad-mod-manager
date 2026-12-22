using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.FileStore;
using NexusMods.Native.FileSystems;
using NexusMods.Native.Fingerprint;
using NexusMods.Paths;

namespace NexusMods.Native.Loadouts;

/// <summary>
/// A file or folder in the game folder, relative to one of the game's locations.
/// </summary>
[PublicAPI]
public readonly record struct GameFolderPath(AbsolutePath Root, RelativePath Path);

/// <summary>
/// What <see cref="GameFolderWriter.BackUp"/> did.
/// </summary>
/// <param name="Hashes">The files the store didn't have.</param>
/// <param name="TotalSize">Their size together.</param>
/// <param name="TooLarge">They are over the size limit, so nothing was stored.</param>
[PublicAPI]
public record GameFolderBackup(ulong[] Hashes, ulong TotalSize, bool TooLarge);

/// <summary>
/// Changes the game folder in the Rust library (<c>native/lilypad_core/src/apply.rs</c>): backs up, deletes and
/// extracts files, and deletes unused folders. Paths are spelled the way the disk spells them, see
/// <see cref="DiskCasing"/>.
/// </summary>
/// <remarks>
/// Calls block; run them on a worker thread.
/// </remarks>
[PublicAPI]
public static unsafe class GameFolderWriter
{
    /// <summary>
    /// Stores the files that <paramref name="store"/> doesn't have yet, all or none, each checked against its hash.
    /// </summary>
    /// <param name="store">The file store.</param>
    /// <param name="files">The files with their xxHash3 and size, as last scanned.</param>
    /// <param name="sizeLimit">Nothing is stored if the new files are larger than this together.</param>
    /// <exception cref="NativeCallException">A file couldn't be read or changed since it was scanned.</exception>
    public static GameFolderBackup BackUp(NativeFileStore store, IEnumerable<(GameFolderPath File, ulong Hash, ulong Size)> files, ulong sizeLimit)
    {
        var roots = new Roots();
        var places = files.Select(file => new object[] { roots.IndexOf(file.File.Root), file.File.Path.ToString(), file.Hash, file.Size }).ToArray();
        var json = ToJson(new BackUpRequest(roots.Paths, places, sizeLimit));

        using var open = new NativeFileStore.Use(store);
        LpBuffer output;
        int code;
        fixed (byte* request = json)
            code = NativeMethods.lp_store_back_up_game_files(open.Pointer, request, (nuint)json.Length, &output);
        return LilypadCore.TakeResult(code, output, CancellationToken.None, NativeFileStore.ReadJson<GameFolderBackup>);
    }

    /// <summary>
    /// Deletes and extracts files, all or none: if anything fails, the folder is as it was before. Only
    /// <see cref="Recover"/> can undo a change that was cut off with the app. On Linux, extracted files that look like
    /// programs are made executable.
    /// </summary>
    /// <param name="store">The file store.</param>
    /// <param name="delete">Files to delete, including those that are replaced.</param>
    /// <param name="extract">Files to extract, with their xxHash3.</param>
    /// <param name="progress">Counts the extracted and then the deleted files, from worker threads.</param>
    /// <returns>The last write time of every extracted file, in the order given.</returns>
    /// <exception cref="NativeCallException">A file isn't stored or is damaged, or the folder couldn't be changed.</exception>
    public static DateTimeOffset[] Apply(
        NativeFileStore store,
        IEnumerable<GameFolderPath> delete,
        IEnumerable<(GameFolderPath File, ulong Hash)> extract,
        Action<NativeProgress>? progress = null)
    {
        var roots = new Roots();
        var toDelete = roots.ToPlaces(delete);
        var toExtract = extract.Select(file => new object[] { roots.IndexOf(file.File.Root), file.File.Path.ToString(), file.Hash }).ToArray();
        var json = ToJson(new ApplyRequest(roots.Paths, toDelete, toExtract));

        using var open = new NativeFileStore.Use(store);
        var pointer = open.Pointer;
        fixed (byte* request = json)
        {
            var start = request;
            var length = (nuint)json.Length;
            var applied = LilypadCore.Run(
                (_, onProgress, context, output) => NativeMethods.lp_store_apply(pointer, start, length, onProgress, context, output),
                progress,
                CancellationToken.None,
                NativeFileStore.ReadJson<Applied>);
            return applied.Modified.Select(static ticks => new DateTimeOffset(ticks, TimeSpan.Zero)).ToArray();
        }
    }

    /// <summary>
    /// Undoes an <see cref="Apply"/> that was cut off, because the app was killed or the computer lost power. Has to run
    /// before the folder is scanned: half of a change would look like something the user did.
    /// </summary>
    /// <param name="store">The file store that was used for the change.</param>
    /// <param name="roots">All locations of the game.</param>
    /// <exception cref="NativeCallException">The files couldn't be put back.</exception>
    public static void Recover(NativeFileStore store, IEnumerable<AbsolutePath> roots)
    {
        var json = ToJson(roots.Select(RealDisk.PathOf));

        using var open = new NativeFileStore.Use(store);
        LpBuffer output;
        int code;
        fixed (byte* request = json)
            code = NativeMethods.lp_store_recover_game_folder(open.Pointer, request, (nuint)json.Length, &output);
        LilypadCore.TakeResult(code, output, CancellationToken.None, LilypadCore.ToArray);
    }

    /// <summary>
    /// Deletes the folders in <paramref name="folders"/>, and the ones around them, that hold no known file any more,
    /// with everything in them. The game's locations themselves are never deleted.
    /// </summary>
    /// <param name="folders">Folders that files were deleted from.</param>
    /// <param name="used">Folders that hold files the app knows.</param>
    /// <exception cref="NativeCallException">A folder couldn't be deleted.</exception>
    public static void Tidy(IEnumerable<GameFolderPath> folders, IEnumerable<GameFolderPath> used)
    {
        var roots = new Roots();
        var toCheck = roots.ToPlaces(folders);
        var toKeep = roots.ToPlaces(used);
        var json = ToJson(new TidyRequest(roots.Paths, toCheck, toKeep));

        LpBuffer output;
        int code;
        fixed (byte* request = json)
            code = NativeMethods.lp_game_folder_tidy(request, (nuint)json.Length, &output);
        LilypadCore.TakeResult(code, output, CancellationToken.None, LilypadCore.ToArray);
    }

    /// <summary>
    /// The root folders of a request. Files point to them by index.
    /// </summary>
    private class Roots
    {
        private readonly Dictionary<AbsolutePath, int> _indices = [];

        public List<string> Paths { get; } = [];

        public int IndexOf(AbsolutePath root)
        {
            if (_indices.TryGetValue(root, out var index)) return index;
            index = Paths.Count;
            Paths.Add(RealDisk.PathOf(root));
            _indices[root] = index;
            return index;
        }

        public object[][] ToPlaces(IEnumerable<GameFolderPath> paths) =>
            paths.Select(path => new object[] { IndexOf(path.Root), path.Path.ToString() }).ToArray();
    }

    private static byte[] ToJson<T>(T request) => JsonSerializer.SerializeToUtf8Bytes(request, SetupFingerprint.JsonOptions);

    private record BackUpRequest(List<string> Roots, object[][] Files, ulong SizeLimit);
    private record ApplyRequest(List<string> Roots, object[][] Delete, object[][] Extract);
    private record Applied(long[] Modified);
    private record TidyRequest(List<string> Roots, object[][] Folders, object[][] Used);
}
