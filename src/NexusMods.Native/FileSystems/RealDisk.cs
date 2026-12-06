using System.Collections;
using System.Reflection;
using NexusMods.Paths;

namespace NexusMods.Native.FileSystems;

/// <summary>
/// Tells whether paths of a file system are plain paths on this machine's disk, which is what the Rust library reads.
/// </summary>
/// <remarks>
/// The app's file system is not <see cref="FileSystem.Shared"/>: <c>AddFileSystem()</c> registers a new
/// <see cref="FileSystem"/>, so comparing with <see cref="FileSystem.Shared"/> is not enough. Overlays (Wine prefix
/// mappings, tests that move known folders) are <see cref="FileSystem"/> instances too, with path mappings that the Rust
/// library knows nothing about. NexusMods.Paths doesn't expose those mappings, so they are read from its private
/// fields; if a package update renames them, this answers <c>false</c> (the .NET code runs) and
/// <c>RealDiskTests</c> fails.
/// </remarks>
public static class RealDisk
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static readonly FieldInfo? PathMappings = typeof(BaseFileSystem).GetField("_pathMappings", Flags);
    internal static readonly FieldInfo? KnownPathMappings = typeof(BaseFileSystem).GetField("_knownPathMappings", Flags);
    internal static readonly FieldInfo? ConvertCrossPlatformPaths = typeof(BaseFileSystem).GetField("_convertCrossPlatformPaths", Flags);

    /// <summary>
    /// <c>true</c> when <paramref name="fileSystem"/> reads and writes this machine's disk with no path mappings.
    /// </summary>
    public static bool Is(IFileSystem fileSystem)
    {
        if (ReferenceEquals(fileSystem, FileSystem.Shared)) return true;
        if (fileSystem.GetType() != typeof(FileSystem)) return false;
        if (PathMappings is null || KnownPathMappings is null || ConvertCrossPlatformPaths is null) return false;

        return IsEmpty(PathMappings.GetValue(fileSystem))
               && IsEmpty(KnownPathMappings.GetValue(fileSystem))
               && ConvertCrossPlatformPaths.GetValue(fileSystem) is false;
    }

    private static bool IsEmpty(object? value) => value is null || value is ICollection { Count: 0 };
}
