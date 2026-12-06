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
        // RealDisk reads private fields of NexusMods.Paths. If a package update renames them, every native path
        // silently turns off; this test is what notices.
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
}
