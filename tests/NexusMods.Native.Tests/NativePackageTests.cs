using System.IO.Hashing;
using FluentAssertions;
using NexusMods.Native.Packaging;

namespace NexusMods.Native.Tests;

public sealed class NativePackageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("lilypad-package-");

    public void Dispose() => _root.Delete(recursive: true);

    private (ulong Hash, string Path) Blob(string name, byte[] contents)
    {
        var path = Path.Combine(_root.FullName, name);
        File.WriteAllBytes(path, contents);
        return (XxHash3.HashToUInt64(contents), path);
    }

    [Fact]
    public void WriteReadExtract_RoundTrips()
    {
        var big = new byte[300_000];
        new Random(1).NextBytes(big);
        var blobs = new[] { Blob("a", "hello"u8.ToArray()), Blob("b", big), Blob("empty", []) };
        var output = Path.Combine(_root.FullName, "setup.lilypad");

        var progress = new List<NativeProgress>();
        var written = NativePackage.Write(output, """{"formatVersion":2}""", """{"files":[]}""", blobs, progress.Add);

        written.Should().BeEquivalentTo(new[]
        {
            new PackageBlobInfo(blobs[0].Hash, 5),
            new PackageBlobInfo(blobs[1].Hash, (ulong)big.Length),
            new PackageBlobInfo(blobs[2].Hash, 0),
        });
        File.Exists(output).Should().BeTrue();
        File.Exists(Path.Combine(_root.FullName, "setup.lilypad.tmp")).Should().BeFalse();
        progress.Should().NotBeEmpty();

        var contents = NativePackage.Read(output);
        contents.Manifest.Should().Be("""{"formatVersion":2}""");
        contents.Fingerprint.Should().Be("""{"files":[]}""");
        contents.Blobs.Should().BeEquivalentTo(written);

        var destination = Path.Combine(_root.FullName, "out");
        NativePackage.Extract(output, [blobs[1].Hash, blobs[2].Hash], destination);
        File.ReadAllBytes(Path.Combine(destination, NativePackage.Hex(blobs[1].Hash))).Should().Equal(big);
        File.ReadAllBytes(Path.Combine(destination, NativePackage.Hex(blobs[2].Hash))).Should().BeEmpty();
        File.Exists(Path.Combine(destination, NativePackage.Hex(blobs[0].Hash))).Should().BeFalse();
    }

    [Fact]
    public void Write_RefusesAFileThatDoesntMatchItsHash()
    {
        var (_, path) = Blob("a", "hello"u8.ToArray());
        var output = Path.Combine(_root.FullName, "setup.lilypad");

        var act = () => NativePackage.Write(output, "{}", null, [(42UL, path)]);

        act.Should().Throw<NativeCallException>().WithMessage("*match*");
        File.Exists(output).Should().BeFalse();
        Directory.GetFiles(_root.FullName).Should().Equal(path);
    }

    [Fact]
    public void Extract_ReportsMissingFiles()
    {
        var output = Path.Combine(_root.FullName, "setup.lilypad");
        NativePackage.Write(output, "{}", null, []);

        var act = () => NativePackage.Extract(output, [42UL], Path.Combine(_root.FullName, "out"));

        act.Should().Throw<NativeCallException>().WithMessage("*missing*");
    }

    [Fact]
    public void Read_RefusesOtherFiles()
    {
        var path = Path.Combine(_root.FullName, "not.lilypad");
        File.WriteAllText(path, "not a zip");

        var act = () => NativePackage.Read(path);

        act.Should().Throw<NativeCallException>();
    }

    [Fact]
    public void Write_CanBeCancelled()
    {
        var big = new byte[8_000_000];
        new Random(2).NextBytes(big);
        var blob = Blob("big", big);
        var output = Path.Combine(_root.FullName, "setup.lilypad");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => NativePackage.Write(output, "{}", null, [blob], cancellationToken: cts.Token);

        act.Should().Throw<OperationCanceledException>();
        File.Exists(output).Should().BeFalse();
    }
}
