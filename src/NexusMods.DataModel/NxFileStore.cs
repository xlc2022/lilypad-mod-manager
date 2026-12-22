using Microsoft.Extensions.Logging;
using NexusMods.Sdk.Settings;
using NexusMods.Hashing.xxHash3;
using NexusMods.Native;
using NexusMods.Native.FileStore;
using NexusMods.Native.FileSystems;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.IO;

namespace NexusMods.DataModel;

/// <summary>
/// A IFileStore implementation that uses the Nx format for storage.
/// </summary>
/// <remarks>
/// The store itself is in the Rust library (<c>native/lilypad_core/src/file_store.rs</c>), which checks every file
/// against its hash. This class only passes it streams (through a temporary folder) and turns its errors into the
/// exceptions of <see cref="IFileStore"/>.
/// </remarks>
public class NxFileStore : IFileStore, IReadOnlyStreamSource
{
    private readonly ILogger<NxFileStore> _logger;
    private readonly AbsolutePath _archiveFolder;
    private readonly IFileSystem _fileSystem;
    private readonly NativeFileStore _store;

    /// <summary>
    /// Constructor
    /// </summary>
    public NxFileStore(
        ILogger<NxFileStore> logger,
        ISettingsManager settingsManager,
        IFileSystem fileSystem)
    {
        _logger = logger;
        _fileSystem = fileSystem;

        var folders = settingsManager.Get<DataModelSettings>().ArchiveLocations.Select(f => f.ToPath(fileSystem)).ToArray();
        _archiveFolder = folders.First();
        _store = NativeFileStore.Open(folders.Select(RealDisk.PathOf).ToArray(), out var problems);
        LogUnreadable(problems);
    }

    /// <summary>
    /// The store in the Rust library, for code there that works on it directly.
    /// </summary>
    internal NativeFileStore Native => _store;

    private void LogUnreadable(IReadOnlyList<StoreArchiveProblem> problems)
    {
        foreach (var problem in problems)
            _logger.LogError("Couldn't read the file store archive {Path}: {Error}", problem.Path, problem.Error);
    }

    /// <summary>
    /// Looks for archives that were added, changed or removed outside this store.
    /// </summary>
    internal void Reload() => LogUnreadable(_store.Reload());

    /// <summary>
    /// Deletes every stored file that isn't in <paramref name="used"/>. Use <see cref="GarbageCollectorRunner"/>, which
    /// knows the used files and waits for operations that haven't saved theirs yet.
    /// </summary>
    internal void Collect(IEnumerable<Hash> used)
    {
        var result = _store.Collect(used.Select(static hash => hash.Value).ToArray());
        foreach (var problem in result.Problems)
            _logger.LogError("Couldn't clean up the file store archive {Path}: {Error}", problem.Path, problem.Error);
        _logger.LogInformation(
            "Cleaned up the file store: removed {Files} files, deleted {Deleted} archives and repacked {Repacked}",
            result.FilesRemoved,
            result.ArchivesDeleted,
            result.ArchivesRepacked);
    }

    /// <inheritdoc />
    public ValueTask<bool> HaveFile(Hash hash) => ValueTask.FromResult(Exists(hash));

    /// <inheritdoc />
    public async Task BackupFiles(IEnumerable<ArchivedFileEntry> enumerable, bool deduplicate = true, CancellationToken token = default)
    {
        var staging = _archiveFolder.Combine("staging-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Files on disk are read where they are; anything else (memory, other archives) is first copied to a
            // temporary folder next to the archives.
            var sources = new List<(ulong Hash, string Source)>();
            foreach (var entry in enumerable.DistinctBy(static x => x.Hash))
            {
                if (deduplicate && Exists(entry.Hash)) continue;

                AbsolutePath source;
                if (entry.StreamFactory is NativeFileStreamFactory { Path: var path } && path.FileSystem is FileSystem)
                {
                    source = path;
                }
                else
                {
                    if (!staging.DirectoryExists()) staging.CreateDirectory();
                    source = staging.Combine(entry.Hash.ToHex());
                    await using var input = await entry.StreamFactory.GetStreamAsync();
                    await using var output = source.Create();
                    await input.CopyToAsync(output, token);
                }

                sources.Add((entry.Hash.Value, RealDisk.PathOf(source)));
            }

            if (sources.Count == 0) return;
            _logger.LogDebug("Backing up {Count} files", sources.Count);
            await Task.Run(() => _store.Add(sources, deduplicate, token), token);
        }
        catch (NativeCallException e)
        {
            // Most often a file whose contents don't match the hash it was given.
            throw new InvalidDataException($"Couldn't add files to the file store: {e.Message}", e);
        }
        finally
        {
            if (staging.DirectoryExists()) staging.DeleteDirectory(recursive: true);
        }
    }

    /// <inheritdoc />
    public async Task ExtractFiles(IEnumerable<(Hash Hash, AbsolutePath Dest)> files, CancellationToken token = default, Action<(int Current, int Max)>? progress = null)
    {
        var wanted = files.ToArray();
        var targets = wanted.Select(static file => (file.Hash.Value, RealDisk.PathOf(file.Dest))).ToArray();
        Action<NativeProgress>? report = progress is null ? null : p => progress(((int)p.FilesDone, (int)p.FilesTotal));
        try
        {
            await Task.Run(() => _store.Extract(targets, report, token), token);
        }
        catch (FileNotStoredException e)
        {
            var hash = Hash.From(e.Hash);
            throw new MissingArchiveException(hash, wanted.First(file => file.Hash == hash).Dest);
        }
        catch (NativeCallException e)
        {
            throw new InvalidDataException(e.Message, e);
        }
    }

    /// <inheritdoc />
    public async Task<Dictionary<Hash, byte[]>> ExtractFiles(IEnumerable<Hash> files, CancellationToken token = default)
    {
        var hashes = files.ToArray();
        var contents = await Task.Run(() => Read(hashes, token), token);
        return hashes.Zip(contents).ToDictionary();
    }

    /// <inheritdoc />
    public async Task<byte[]> Load(Hash hash, CancellationToken token = default)
    {
        if (hash == Hash.Zero) throw new ArgumentNullException(nameof(hash));
        return (await Task.Run(() => Read([hash], token), token))[0];
    }

    private byte[][] Read(Hash[] hashes, CancellationToken token)
    {
        try
        {
            return _store.Read(hashes.Select(static hash => hash.Value).ToArray(), token);
        }
        catch (FileNotStoredException e)
        {
            throw new MissingArchiveException(Hash.From(e.Hash));
        }
        catch (NativeCallException e)
        {
            throw new InvalidDataException(e.Message, e);
        }
    }

    /// <inheritdoc />
    public Task<Stream> GetFileStream(Hash hash, CancellationToken token = default)
    {
        if (hash == Hash.Zero) return Task.FromResult(Stream.Null);
        try
        {
            return Task.FromResult(_store.OpenRead(hash.Value));
        }
        catch (FileNotStoredException)
        {
            throw new MissingArchiveException(hash);
        }
        catch (NativeCallException e)
        {
            throw new InvalidDataException(e.Message, e);
        }
    }

    /// <summary>
    /// Which archive a file is in, and the size of the file.
    /// </summary>
    internal bool TryGetLocation(Hash hash, out AbsolutePath archivePath, out Size size)
    {
        archivePath = default(AbsolutePath);
        size = Size.Zero;
        if (!Exists(hash)) return false;

        var location = _store.Locate(hash.Value);
        archivePath = _fileSystem.FromUnsanitizedFullPath(location.Archive);
        size = Size.From(location.Size);
        return true;
    }

#region IReadOnlyStreamSource
    /// <inheritdoc />
    public async ValueTask<Stream?> OpenAsync(Hash hash, CancellationToken cancellationToken = default)
    {
        if (!Exists(hash)) return null;
        return await GetFileStream(hash, cancellationToken);
    }

    /// <inheritdoc />
    public bool Exists(Hash hash) => _store.Have(hash.Value);

    /// <inheritdoc />
    public SourcePriority Priority => SourcePriority.Backup;
#endregion
}
