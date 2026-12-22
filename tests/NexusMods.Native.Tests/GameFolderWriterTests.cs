using System.Text;
using FluentAssertions;
using NexusMods.Native.FileStore;
using NexusMods.Native.Loadouts;
using NexusMods.Paths;
using Xunit;

namespace NexusMods.Native.Tests;

public sealed class GameFolderWriterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("lilypad-game-folder-").FullName;
    private readonly NativeFileStore _store;

    public GameFolderWriterTests()
    {
        Directory.CreateDirectory(OnDisk(""));
        _store = NativeFileStore.Open([Path.Combine(_folder, "store")], out _);
    }

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private string OnDisk(string path) => Path.Combine(_folder, "game", path);

    private GameFolderPath InGame(string path) => new(FileSystem.Shared.FromUnsanitizedFullPath(OnDisk("")), RelativePath.FromUnsanitizedInput(path));

    private static ulong Hash(string text) => LilypadCore.XxHash3(Encoding.UTF8.GetBytes(text));

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(OnDisk(path))!);
        File.WriteAllText(OnDisk(path), text);
    }

    [Fact]
    public void BacksUpDeletesExtractsAndTidies()
    {
        Write("mods/a/file.txt", "one");
        Write("mods/b/file.txt", "two");

        var backup = GameFolderWriter.BackUp(_store, [(InGame("mods/a/file.txt"), Hash("one"), 3), (InGame("mods/b/file.txt"), Hash("two"), 3)], sizeLimit: 6);
        backup.TooLarge.Should().BeFalse();
        backup.TotalSize.Should().Be(6);
        backup.Hashes.Should().Equal(Hash("one"), Hash("two"));

        // Both files swap places, and one goes away
        var progress = new List<NativeProgress>();
        var times = GameFolderWriter.Apply(
            _store,
            [InGame("mods/a/file.txt"), InGame("mods/b/file.txt")],
            [(InGame("mods/b/file.txt"), Hash("one")), (InGame("new.txt"), Hash("two"))],
            p => { lock (progress) progress.Add(p); });

        File.Exists(OnDisk("mods/a/file.txt")).Should().BeFalse();
        File.ReadAllText(OnDisk("mods/b/file.txt")).Should().Be("one");
        File.ReadAllText(OnDisk("new.txt")).Should().Be("two");
        times.Select(time => time.UtcDateTime).Should().Equal(File.GetLastWriteTimeUtc(OnDisk("mods/b/file.txt")), File.GetLastWriteTimeUtc(OnDisk("new.txt")));
        progress.Should().NotBeEmpty().And.OnlyContain(p => p.FilesTotal == 4);

        GameFolderWriter.Tidy([InGame("mods/a")], [InGame("mods/b"), InGame("")]);
        Directory.Exists(OnDisk("mods/a")).Should().BeFalse();
        Directory.Exists(OnDisk("mods/b")).Should().BeTrue();
    }

    [Fact]
    public void BacksUpNothingOverTheLimit()
    {
        Write("file.txt", "one");
        var backup = GameFolderWriter.BackUp(_store, [(InGame("file.txt"), Hash("one"), 3)], sizeLimit: 2);
        backup.TooLarge.Should().BeTrue();
        _store.Have(Hash("one")).Should().BeFalse();
    }

    [Fact]
    public void AMissingFileStopsTheApplyBeforeItChangesAnything()
    {
        Write("old.txt", "old");
        var act = () => GameFolderWriter.Apply(_store, [InGame("old.txt")], [(InGame("new.txt"), Hash("not stored"))]);
        act.Should().Throw<NativeCallException>().WithMessage("*new.txt*");
        File.Exists(OnDisk("old.txt")).Should().BeTrue();
    }
}
