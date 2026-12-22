using JetBrains.Annotations;
using NexusMods.Paths;

namespace NexusMods.DataModel;

/// <summary>
/// The app's own files in a folder of <see cref="DataModelSettings.ArchiveLocations"/>. The user picks these folders, so
/// anything else can be in them too.
/// </summary>
[PublicAPI]
public static class StorageFolder
{
    private const string JournalPrefix = "apply-";
    private static readonly string[] JournalEndings = [".journal", ".journal-new"];
    private static readonly string[] ArchiveEndings = [".nx", ".nx.writing"];

    /// <summary>
    /// Finds the files the file store wrote. It gives them random names and puts them directly into the folder.
    /// </summary>
    public static AbsolutePath[] FindOwnFiles(AbsolutePath folder)
    {
        if (!folder.DirectoryExists()) return [];
        return folder.EnumerateFiles(recursive: false).Where(file => IsOwnFile(file.FileName)).ToArray();
    }

    private static bool IsOwnFile(string name)
    {
        return HasId(name, prefix: "", ArchiveEndings) || HasId(name, JournalPrefix, JournalEndings);
    }

    private static bool HasId(string name, string prefix, string[] endings)
    {
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return false;
        return endings.Any(ending => name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(name.AsSpan()[prefix.Length..^ending.Length], "D", out _));
    }
}
