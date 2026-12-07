using System.Collections;
using System.Reflection;
using NexusMods.Paths;

namespace NexusMods.Native.FileSystems;

/// <summary>
/// Turns paths into what the Rust library reads: plain paths on this machine's disk.
/// </summary>
/// <remarks>
/// The app's file system is not <see cref="FileSystem.Shared"/>: <c>AddFileSystem()</c> registers a new
/// <see cref="FileSystem"/>, so comparing with <see cref="FileSystem.Shared"/> is not enough. Overlays (Wine prefix
/// mappings, tests that move known folders) are <see cref="FileSystem"/> instances too, with path mappings that the Rust
/// library knows nothing about. NexusMods.Paths doesn't expose those mappings, so they are read from its private
/// fields and methods; if a package update renames them, <see cref="PathOf"/> throws and <c>RealDiskTests</c> fails.
/// Nothing falls back to .NET code: a path the Rust library can't read is an error, not a reason to take another
/// code path.
/// </remarks>
public static class RealDisk
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static readonly FieldInfo? PathMappings = typeof(BaseFileSystem).GetField("_pathMappings", Flags);
    internal static readonly FieldInfo? KnownPathMappings = typeof(BaseFileSystem).GetField("_knownPathMappings", Flags);
    internal static readonly FieldInfo? ConvertCrossPlatformPaths = typeof(BaseFileSystem).GetField("_convertCrossPlatformPaths", Flags);
    internal static readonly MethodInfo? GetMappedPath = typeof(BaseFileSystem).GetMethod("GetMappedPath", Flags, [typeof(AbsolutePath)]);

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

    /// <summary>
    /// The path of <paramref name="path"/> on this machine's disk, for the Rust library. Paths of an overlay
    /// (a Wine prefix mapping <c>C:/...</c> to a folder) are mapped to where they really are.
    /// </summary>
    /// <exception cref="NotSupportedException">The path is not on this machine's disk (an in-memory file system).</exception>
    public static string PathOf(AbsolutePath path)
    {
        var fileSystem = path.FileSystem;
        if (Is(fileSystem)) return path.ToNativeSeparators(fileSystem.OS);

        if (fileSystem.GetType() == typeof(FileSystem))
        {
            if (GetMappedPath is null)
                throw new NotSupportedException($"Can't map `{path}` to the disk: NexusMods.Paths no longer has BaseFileSystem.GetMappedPath");

            var mapped = (AbsolutePath)GetMappedPath.Invoke(fileSystem, [path])!;
            return mapped.ToNativeSeparators(OSInformation.Shared);
        }

        throw new NotSupportedException($"`{path}` is on a {fileSystem.GetType().Name}, not on this machine's disk, so the native library can't read it");
    }
}
