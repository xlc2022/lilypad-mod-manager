using System.IO.Hashing;
using FluentAssertions;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.Tests;

public sealed class SetupFingerprintTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("lilypad-fingerprint-");

    public void Dispose() => _root.Delete(recursive: true);

    private void Write(string relativePath, string contents)
    {
        var path = Path.Combine(_root.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    private FingerprintScanRequest Request(params string[] exclude) => new()
    {
        Roots = [new FingerprintRoot("Game", _root.FullName)],
        Exclude = exclude,
    };

    [Fact]
    public void ScanListsFilesWithDotNetCompatibleHashes()
    {
        Write("bin/x64/Cyberpunk2077.exe", "exe");
        Write("archive/pc/mod/a.archive", "mod");

        var manifest = SetupFingerprint.Scan(Request());

        manifest.FileCount.Should().Be(2);
        manifest.Files.Select(f => f.Path).Should().Equal("archive/pc/mod/a.archive", "bin/x64/Cyberpunk2077.exe");
        manifest.Files[1].Hash.Should().Be(XxHash3.HashToUInt64("exe"u8).ToString("x16"));
        manifest.Fingerprint.Should().HaveLength(16);
    }

    [Fact]
    public void ExcludedFilesAreLeftOut()
    {
        Write("r6/logs/redscript_rCURRENT.log", "log");
        Write("r6/scripts/mod.reds", "code");

        var manifest = SetupFingerprint.Scan(Request("Game/r6/logs/**"));

        manifest.Files.Select(f => f.Path).Should().Equal("r6/scripts/mod.reds");
    }

    [Fact]
    public void CachedHashIsUsedWhenSizeAndTimeMatch()
    {
        Write("a.txt", "real");
        var info = new FileInfo(Path.Combine(_root.FullName, "a.txt"));
        var cache = new FingerprintCacheEntry("Game", "a.txt", (ulong)info.Length, new DateTimeOffset(info.LastWriteTimeUtc), 42);

        var manifest = SetupFingerprint.Scan(Request() with { Cache = [cache] });

        manifest.Files.Single().Hash.Should().Be(42UL.ToString("x16"),
            because: ".NET and Rust must agree on the file's modification time, or the cache never hits");
    }

    [Fact]
    public void CompareFindsMissingExtraAndChangedFiles()
    {
        Write("same.txt", "same");
        Write("changed.txt", "before");
        Write("removed.txt", "x");
        var expected = SetupFingerprint.Scan(Request());

        Write("changed.txt", "after");
        File.Delete(Path.Combine(_root.FullName, "removed.txt"));
        Write("added.txt", "y");
        var actual = SetupFingerprint.Scan(Request());

        var comparison = SetupFingerprint.Compare(expected, actual);
        comparison.Same.Should().BeFalse();
        comparison.Missing.Select(f => f.Path).Should().Equal("removed.txt");
        comparison.Extra.Select(f => f.Path).Should().Equal("added.txt");
        comparison.Changed.Select(f => f.Path).Should().Equal("changed.txt");

        SetupFingerprint.Compare(actual, SetupFingerprint.Scan(Request())).Same.Should().BeTrue();
    }

    [Fact]
    public void ProgressIsReported()
    {
        for (var i = 0; i < 20; i++) Write($"f{i}.txt", new string('x', i));
        var reports = new List<NativeProgress>();

        SetupFingerprint.Scan(Request(), p => { lock (reports) reports.Add(p); });

        reports.Should().NotBeEmpty();
        reports.Last().FilesDone.Should().Be(20);
        reports.Last().FilesTotal.Should().Be(20);
    }

    [Fact]
    public void MissingFolderIsAnError()
    {
        var request = new FingerprintScanRequest { Roots = [new FingerprintRoot("Game", Path.Combine(_root.FullName, "nope"))] };
        var act = () => SetupFingerprint.Scan(request);
        act.Should().Throw<NativeCallException>().WithMessage("*does not exist*");
    }
}
