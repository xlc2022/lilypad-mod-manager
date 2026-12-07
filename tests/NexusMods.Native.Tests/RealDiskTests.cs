using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Native.FileSystems;
using NexusMods.Paths;

namespace NexusMods.Native.Tests;

public class RealDiskTests
{
    [Fact]
    public void TheMappingFieldsStillExist()
    {
        // RealDisk reads private members of NexusMods.Paths. If a package update renames them, paths of overlays
        // can't be mapped any more; this test is what notices.
        RealDisk.GetMappedPath.Should().NotBeNull();
        RealDisk.PathMappings.Should().NotBeNull();
        RealDisk.KnownPathMappings.Should().NotBeNull();
        RealDisk.ConvertCrossPlatformPaths.Should().NotBeNull();
    }

    [Fact]
    public void TheSharedFileSystemIsTheRealDisk() => RealDisk.Is(FileSystem.Shared).Should().BeTrue();

    [Fact]
    public void TheAppsFileSystemIsTheRealDisk()
    {
        var fileSystem = new ServiceCollection().AddFileSystem().BuildServiceProvider().GetRequiredService<IFileSystem>();
        ReferenceEquals(fileSystem, FileSystem.Shared).Should().BeFalse("this is why a reference check isn't enough");
        RealDisk.Is(fileSystem).Should().BeTrue();
    }

    [Fact]
    public void OverlaysAreNot()
    {
        var root = FileSystem.Shared.GetKnownPath(KnownPath.TempDirectory);
        var mappedPaths = FileSystem.Shared.CreateOverlayFileSystem(
            new Dictionary<AbsolutePath, AbsolutePath> { { root.Combine("a"), root.Combine("b") } },
            new Dictionary<KnownPath, AbsolutePath>());
        var mappedKnownPaths = FileSystem.Shared.CreateOverlayFileSystem(
            new Dictionary<AbsolutePath, AbsolutePath>(),
            new Dictionary<KnownPath, AbsolutePath> { { KnownPath.HomeDirectory, root } });

        RealDisk.Is(mappedPaths).Should().BeFalse();
        RealDisk.Is(mappedKnownPaths).Should().BeFalse();
    }

    [Fact]
    public void InMemoryFileSystemsAreNot() => RealDisk.Is(new InMemoryFileSystem()).Should().BeFalse();

    [Fact]
    public void PathsOfTheRealDiskAreKept()
    {
        var path = FileSystem.Shared.GetKnownPath(KnownPath.TempDirectory).Combine("a/b.txt");
        RealDisk.PathOf(path).Should().Be(path.ToNativeSeparators(OSInformation.Shared));
    }

    [Fact]
    public void PathsOfOverlaysAreMappedToTheDisk()
    {
        var root = FileSystem.Shared.GetKnownPath(KnownPath.TempDirectory);
        var overlay = FileSystem.Shared.CreateOverlayFileSystem(
            new Dictionary<AbsolutePath, AbsolutePath> { { root.Combine("a"), root.Combine("b") } },
            new Dictionary<KnownPath, AbsolutePath>());

        var mapped = RealDisk.PathOf(overlay.FromUnsanitizedFullPath(root.Combine("a").Combine("c.txt").ToString()));
        mapped.Should().Be(root.Combine("b").Combine("c.txt").ToNativeSeparators(OSInformation.Shared));
    }

    [Fact]
    public void PathsInMemoryAreRefused()
    {
        var fileSystem = new InMemoryFileSystem();
        var act = () => RealDisk.PathOf(fileSystem.FromUnsanitizedFullPath(FileSystem.Shared.GetKnownPath(KnownPath.TempDirectory).ToString()));
        act.Should().Throw<NotSupportedException>();
    }
}
