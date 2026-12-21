using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;
using NexusMods.Paths;

namespace NexusMods.Native.FileSystems;

/// <summary>
/// Spells paths the way the disk does, in the Rust library (<c>native/lilypad_core/src/disk_case.rs</c>). The app
/// matches paths ignoring case, but a Linux disk tells <c>Plugins</c> and <c>plugins</c> apart.
/// </summary>
[PublicAPI]
public static class DiskCasing
{
    /// <summary>
    /// Where each file is on disk, or where it has to go: folders and files that exist under any casing are reused, and
    /// new folders get the same casing for all <paramref name="files"/>. Results are in the same order.
    /// </summary>
    /// <param name="files">Paths relative to a folder. The casing of the folder itself isn't changed.</param>
    public static AbsolutePath[] Resolve(IReadOnlyList<(AbsolutePath Root, RelativePath Path)> files)
    {
        if (files.Count == 0) return [];

        var roots = new List<string>();
        var rootIndices = new Dictionary<AbsolutePath, int>();
        var paths = new PathToSpell[files.Count];
        for (var i = 0; i < files.Count; i++)
        {
            var (root, path) = files[i];
            if (!rootIndices.TryGetValue(root, out var index))
            {
                index = roots.Count;
                rootIndices[root] = index;
                roots.Add(RealDisk.PathOf(root));
            }

            paths[i] = new PathToSpell(index, path.ToString());
        }

        var request = JsonSerializer.SerializeToUtf8Bytes(new SpellRequest(roots, paths), SetupFingerprint.JsonOptions);
        var result = JsonSerializer.Deserialize<SpellResult>(LilypadCore.DiskSpellPaths(request), SetupFingerprint.JsonOptions)
                     ?? throw new NativeCallException("no spelled paths");

        return files.Select((file, i) => file.Root.Combine(RelativePath.FromUnsanitizedInput(result.Paths[i]))).ToArray();
    }

    private record SpellRequest(List<string> Roots, PathToSpell[] Paths);
    private record PathToSpell(int Root, string Path);
    private record SpellResult(List<string> Paths);
}
