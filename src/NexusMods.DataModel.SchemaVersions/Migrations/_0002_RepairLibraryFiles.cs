using System.Text.RegularExpressions;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk.Library;

namespace NexusMods.DataModel.SchemaVersions.Migrations;

/// <summary>
/// Repairs what older versions stored about library files:
/// <list type="bullet">
/// <item>Files downloaded from Nexus Mods got the random name of the temporary file they were downloaded to. Cyberpunk
/// 2077 mods are installed into folders named after it. It's rebuilt as <c>name-mod id-version-upload time</c>, how
/// Nexus Mods named files for years. Newer names end in a code that wasn't stored, but the mod's name is read the same
/// from both. The archive's extension wasn't stored either, so the old one stays.</item>
/// <item>Files downloaded from other sites could have quotation marks around their name.</item>
/// <item>Archives made from the bundled mods of a collection had two sizes, 0 and the right one.</item>
/// </list>
/// </summary>
public partial class _0002_RepairLibraryFiles : ITransactionalMigration
{
    public static (MigrationId Id, string Name) IdAndName { get; } = MigrationId.ParseNameAndId(nameof(_0002_RepairLibraryFiles));

    private readonly List<(EntityId Id, RelativePath FileName)> _fileNames = [];
    private readonly List<(EntityId Id, string Name)> _itemNames = [];
    private readonly List<EntityId> _withTwoSizes = [];

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?<extension>\\.[^.]*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex TemporaryFileName();

    /// <summary>
    /// Versions of which it's certain how they appear in a file name, and that they don't change which part of it is
    /// read as the mod's name.
    /// </summary>
    [GeneratedRegex(@"^[A-Za-z0-9_]+(\.[A-Za-z0-9_]+){0,2}$")]
    private static partial Regex SimpleVersion();

    [GeneratedRegex("""^[^<>:"/\\|?*\x00-\x1F]+$""")]
    private static partial Regex ValidFileName();

    /// <inheritdoc />
    public Task Prepare(IDb db)
    {
        foreach (var item in NexusModsLibraryItem.All(db))
        {
            var file = LibraryFile.Load(db, item.Id);
            if (!file.IsValid()) continue;

            var match = TemporaryFileName().Match(file.FileName.ToString());
            if (!match.Success) continue;

            var metadata = item.FileMetadata;
            if (!metadata.IsValid() || !metadata.ModPage.IsValid()) continue;

            var name = metadata.Name;
            if (!ValidFileName().IsMatch(name) || name != name.Trim() || !SimpleVersion().IsMatch(metadata.Version)) continue;

            var fileName = $"{name}-{metadata.ModPage.Uid.ModId.Value}-{metadata.Version.Replace('.', '-')}-{metadata.UploadedAt.ToUnixTimeSeconds()}";
            _fileNames.Add((item.Id, RelativePath.FromUnsanitizedInput(fileName + match.Groups["extension"].Value)));
        }

        foreach (var download in DirectDownloadLibraryFile.All(db))
        {
            var file = download.AsLocalFile().AsLibraryFile();
            if (Unquote(file.FileName.ToString()) is { } fileName) _fileNames.Add((file.Id, RelativePath.FromUnsanitizedInput(fileName)));
            if (Unquote(file.AsLibraryItem().Name) is { } name) _itemNames.Add((file.Id, name));
        }

        var sizeAttribute = db.AttributeCache.GetAttributeId(LibraryFile.Size.Id);
        foreach (var archive in ManuallyCreatedArchive.All(db))
        {
            if (db.Get(archive.Id).Count(datom => datom.A == sizeAttribute) > 1) _withTwoSizes.Add(archive.Id);
        }

        return Task.CompletedTask;
    }

    private static string? Unquote(string name)
    {
        return name.Length > 2 && name[0] == '"' && name[^1] == '"' ? name[1..^1] : null;
    }

    /// <inheritdoc />
    public void Migrate(ITransaction tx, IDb db)
    {
        foreach (var (id, fileName) in _fileNames)
            tx.Add(id, LibraryFile.FileName, fileName);

        foreach (var (id, name) in _itemNames)
            tx.Add(id, LibraryItem.Name, name);

        foreach (var id in _withTwoSizes)
            tx.Retract(id, LibraryFile.Size, Size.Zero);
    }
}
