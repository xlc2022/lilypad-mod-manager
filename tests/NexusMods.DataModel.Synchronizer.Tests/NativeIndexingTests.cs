using System.Collections.Frozen;
using FluentAssertions;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Backend.Games;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.Hashing.xxHash3.Paths;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// Game folder rescans read the disk through the Rust library. These tests check its results against what the test
/// itself reads from the disk with .NET (paths, sizes, times, full xxHash3).
/// </summary>
public class NativeIndexingTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<NativeIndexingTests>(helper)
{
    private GameLocationsService Native => new(ServiceProvider);

    private async Task Write(string relativePath, byte[] contents)
    {
        var path = GameInstallation.Locations[LocationId.Game].Path.Combine(relativePath);
        path.Parent.CreateDirectory();
        await path.WriteAllBytesAsync(contents);
    }

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>
    /// Files on both sides of the minimal hash's size limits, nested folders, an empty file and a dot file.
    /// </summary>
    private async Task WriteModdedFiles()
    {
        await Write("archive/pc/mod/small.archive", Bytes(100, 1));
        await Write("archive/pc/mod/limit.archive", Bytes(128 * 1024, 2));
        await Write("archive/pc/mod/over_limit.archive", Bytes(128 * 1024 + 1, 3));
        await Write("archive/pc/mod/big.archive", Bytes(3 * 1024 * 1024 + 17, 4));
        await Write("bin/x64/plugins/cyber_engine_tweaks/mods/deep/nested/init.lua", "print('hi')"u8.ToArray());
        await Write("r6/scripts/empty.reds", []);
        await Write("r6/scripts/.hidden_config", Bytes(10, 5));
    }

    private static object Describe(IndexGameResult result) => new
    {
        New = result.NewFiles.Values.Select(Describe).OrderBy(x => x).ToArray(),
        Modified = result.ModifiedFiles.Values.Select(Describe).OrderBy(x => x).ToArray(),
        Removed = result.RemovedFiles.Select(p => p.ToString()).OrderBy(x => x).ToArray(),
    };

    private static string Describe(IndexFileResult f) => $"{f.Path} {f.Hash} {f.Size} {f.LastModified.UtcTicks}";

    private FrozenDictionary<GamePath, DiskStateEntry.ReadOnly> DiskState(Loadout.ReadOnly loadout)
    {
        loadout = loadout.Rebase();
        return DiskStateEntry.FindByGame(loadout.Db, loadout.Installation)
            .ToFrozenDictionary(e => (GamePath)DiskStateEntry.Path.Get(e), e => e);
    }

    private Task<IndexGameResult> IndexNative(FrozenDictionary<GamePath, DiskStateEntry.ReadOnly> previous) =>
        Task.Run(() => Native.IndexGameNative(GameInstallation, GameInstallation.Locations.GetTopLevelLocations().ToArray(), previous, GamePathFilters.Empty, CancellationToken.None));

    /// <summary>
    /// What a rescan should report, read by the test itself: files that are new or whose size or time differ from
    /// <paramref name="previous"/>, and files of <paramref name="previous"/> that are gone.
    /// </summary>
    private async Task<IndexGameResult> Expected(FrozenDictionary<GamePath, DiskStateEntry.ReadOnly> previous, IGamePathFilter filter)
    {
        var newFiles = new Dictionary<GamePath, IndexFileResult>();
        var modifiedFiles = new Dictionary<GamePath, IndexFileResult>();
        var seen = new HashSet<GamePath>();
        foreach (var (_, root) in GameInstallation.Locations.GetTopLevelLocations())
        {
            if (!root.DirectoryExists()) continue;
            foreach (var file in root.EnumerateFiles())
            {
                var gamePath = GameInstallation.Locations.ToGamePath(file);
                if (filter.ShouldFilter(gamePath) || !seen.Add(gamePath)) continue;

                var info = file.FileInfo;
                var modified = new DateTimeOffset(info.LastWriteTimeUtc);
                var isNew = !previous.TryGetValue(gamePath, out var before);
                if (!isNew && before.LastModified == modified && before.Size == info.Size) continue;

                var result = new IndexFileResult(gamePath, await file.XxHash3Async(), info.Size, modified);
                if (isNew) newFiles[gamePath] = result;
                else modifiedFiles[gamePath] = result;
            }
        }

        return new IndexGameResult(newFiles.ToFrozenDictionary(), modifiedFiles.ToFrozenDictionary(), previous.Keys.Except(seen).ToFrozenSet());
    }

    [Fact]
    public async Task FirstScan_FindsEveryFileWithItsHash()
    {
        await WriteModdedFiles();
        var empty = FrozenDictionary<GamePath, DiskStateEntry.ReadOnly>.Empty;

        var native = await IndexNative(empty);
        var expected = await Expected(empty, GamePathFilters.Empty);

        native.NewFiles.Should().NotBeEmpty();
        Describe(native).Should().BeEquivalentTo(Describe(expected), o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task Rescan_FindsTheChanges()
    {
        await WriteModdedFiles();
        var loadout = await CreateLoadout();
        var previous = DiskState(loadout);
        previous.Should().NotBeEmpty();

        // Change one file, add one, delete one; leave the rest untouched.
        await Write("archive/pc/mod/big.archive", Bytes(3 * 1024 * 1024 + 17, 40));
        await Write("archive/pc/mod/added.archive", Bytes(500, 41));
        GameInstallation.Locations[LocationId.Game].Path.Combine("archive/pc/mod/small.archive").Delete();

        var native = await IndexNative(previous);
        var expected = await Expected(previous, GamePathFilters.Empty);

        Describe(native).Should().BeEquivalentTo(Describe(expected), o => o.WithStrictOrdering());
        native.ModifiedFiles.Keys.Select(p => p.Path.ToString()).Should().Contain("archive/pc/mod/big.archive");
        native.NewFiles.Keys.Select(p => p.Path.ToString()).Should().Equal("archive/pc/mod/added.archive");
        native.RemovedFiles.Select(p => p.Path.ToString()).Should().Equal("archive/pc/mod/small.archive");
    }

    [Fact]
    public async Task Filter_IsApplied()
    {
        await WriteModdedFiles();
        var empty = FrozenDictionary<GamePath, DiskStateEntry.ReadOnly>.Empty;
        var filter = GamePathFilters.Create(p => p.Path.StartsWith("archive"));

        var native = await Task.Run(() => Native.IndexGameNative(GameInstallation, GameInstallation.Locations.GetTopLevelLocations().ToArray(), empty, filter, CancellationToken.None));
        var expected = await Expected(empty, filter);

        Describe(native).Should().BeEquivalentTo(Describe(expected), o => o.WithStrictOrdering());
        native.NewFiles.Keys.Should().NotContain(p => p.Path.StartsWith("archive"));
    }

    [Fact]
    public async Task AFullLoadoutCycleRescansWithTheNativeIndexer()
    {
        // A whole loadout cycle through the normal service: create, synchronize, rescan.
        await WriteModdedFiles();
        var loadout = await CreateLoadout();
        await Synchronizer.Synchronize(loadout);
        await Write("archive/pc/mod/later.archive", Bytes(64, 7));
        await Synchronizer.ReindexState(GameInstallation);

        DiskState(loadout).Keys.Select(p => p.Path.ToString()).Should().Contain("archive/pc/mod/later.archive");
    }
}
