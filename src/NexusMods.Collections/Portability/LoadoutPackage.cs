using System.Text.Json;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using NexusMods.Native;
using NexusMods.Native.Packaging;
using NexusMods.Paths;

namespace NexusMods.Collections.Portability;

/// <summary>
/// A loadout package is a single file (a zip archive, read and written by the Rust library) that holds everything needed to rebuild a
/// loadout on another installation of the app:
/// <list type="bullet">
/// <item><c>manifest.json</c>: the loadout's records (mods, files, load order, conflict rules)
/// and where each mod came from.</item>
/// <item><c>blobs/&lt;hash&gt;</c>: the contents of every file that can't be downloaded again,
/// such as your own edits, generated files and mods that weren't downloaded from Nexus Mods.</item>
/// <item><c>fingerprint.json</c> (optional): the same-setup fingerprint of the exporting machine's game folder,
/// so another machine can check that it runs the same files. See <see cref="SetupFingerprintService"/>.</item>
/// </list>
/// Mods downloaded from Nexus Mods are not stored in the package. They are downloaded again on import.
/// </summary>
[PublicAPI]
public static class LoadoutPackage
{
    /// <summary>
    /// File extension of a loadout package.
    /// </summary>
    public const string Extension = ".lpd";

    /// <summary>
    /// Version of the package format written by this build.
    /// </summary>
    /// <remarks>
    /// Version 2: the container is read and written by the Rust library (<c>native/lilypad_core/src/package.rs</c>);
    /// stored files are zstd-compressed and checked against their hashes. Version 1 files are not read.
    /// Version 3: Nexus Mods collections carry <see cref="PackageCollection.Link"/>, so an import can keep their link
    /// to Nexus Mods. Version 2 files are not read.
    /// </remarks>
    public const int CurrentFormatVersion = 3;

    /// <summary>
    /// Reads the contents list of a setup file through the native library.
    /// </summary>
    /// <exception cref="InvalidDataException">The file isn't a setup file or is damaged.</exception>
    internal static PackageContents ReadContents(AbsolutePath path, CancellationToken cancellationToken)
    {
        try
        {
            return NativePackage.Read(path.ToNativeSeparators(OSInformation.Shared), cancellationToken);
        }
        catch (NativeCallException e)
        {
            throw new InvalidDataException(Sentence(e.Message), e);
        }
    }

    /// <summary>
    /// Reads and checks the manifest of a setup file.
    /// </summary>
    /// <exception cref="InvalidDataException">The file isn't a setup file, is damaged, or is from another format version.</exception>
    internal static LoadoutPackageManifest ParseManifest(string json)
    {
        LoadoutPackageManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<LoadoutPackageManifest>(json, JsonOptions);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("The setup file's manifest is damaged.", e);
        }

        if (manifest is null) throw new InvalidDataException("The setup file's manifest is empty.");

        if (manifest.FormatVersion > CurrentFormatVersion)
            throw new InvalidDataException($"This setup file was made by a newer version of Lilypad Mod Manager (format {manifest.FormatVersion}). Update the app to import it.");
        if (manifest.FormatVersion < CurrentFormatVersion)
            throw new InvalidDataException($"This setup file was made by an early test version of Lilypad Mod Manager (format {manifest.FormatVersion}). Export it again with this version.");

        return manifest;
    }

    internal static string Sentence(string message)
    {
        if (message.Length == 0) return message;
        message = char.ToUpperInvariant(message[0]) + message[1..];
        return message.EndsWith('.') ? message : message + ".";
    }

    /// <summary>
    /// JSON options for the manifest.
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };
}

/// <summary>
/// The manifest stored in a loadout package.
/// </summary>
[PublicAPI]
public record LoadoutPackageManifest
{
    /// <summary>Package format version.</summary>
    public required int FormatVersion { get; init; }

    /// <summary>Name and version of the app that wrote the package.</summary>
    public required string CreatedBy { get; init; }

    /// <summary>When the package was written.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Name of the exported loadout.</summary>
    public required string LoadoutName { get; init; }

    /// <summary>The Nexus Mods game id of the game the loadout is for.</summary>
    public required uint GameId { get; init; }

    /// <summary>Display name of the game.</summary>
    public required string GameName { get; init; }

    /// <summary>Store the game was installed from on the exporting machine (e.g. Steam).</summary>
    public required string Store { get; init; }

    /// <summary>Game version on the exporting machine, if known.</summary>
    public string? GameVersion { get; init; }

    /// <summary>
    /// Same-setup fingerprint of the exporting machine's game folder (16 hex digits), if it was computed.
    /// The full file list is in <c>fingerprint.json</c>. Older packages don't have it.
    /// </summary>
    public string? Fingerprint { get; init; }

    /// <summary>Store build ids of the game on the exporting machine (e.g. Steam depot manifest ids).</summary>
    public required string[] LocatorIds { get; init; }

    /// <summary>Id of the loadout entity in <see cref="Entities"/>.</summary>
    public required ulong LoadoutEntity { get; init; }

    /// <summary>Id of the game installation entity that the exported records point to.</summary>
    public required ulong InstallationEntity { get; init; }

    /// <summary>Attributes used by <see cref="Entities"/>; datoms refer to them by index.</summary>
    public required List<PackageAttribute> Attributes { get; init; }

    /// <summary>The loadout's records.</summary>
    public required List<PackageEntity> Entities { get; init; }

    /// <summary>Library items (mod archives) that the loadout's mods were installed from.</summary>
    public required List<PackageLibraryItem> LibraryItems { get; init; }

    /// <summary>File contents stored in the package.</summary>
    public required List<PackageBlob> Blobs { get; init; }

    /// <summary>Collections in the loadout. Nexus Mods collections carry what an import needs to re-link them.</summary>
    public required List<PackageCollection> Collections { get; init; }
}

/// <summary>
/// An attribute, by its full name (namespace/name) and the type tag of its values.
/// </summary>
[PublicAPI]
public record PackageAttribute(string Name, byte Tag);

/// <summary>
/// One record with all of its values.
/// </summary>
[PublicAPI]
public record PackageEntity(ulong Id, List<PackageDatom> Datoms);

/// <summary>
/// One value of a record: the index into <see cref="LoadoutPackageManifest.Attributes"/> and the raw value.
/// </summary>
[PublicAPI]
public record PackageDatom(int A, byte[] V);

/// <summary>
/// Where a library item came from.
/// </summary>
[PublicAPI]
public enum PackageLibraryItemSource
{
    /// <summary>Downloaded from Nexus Mods; downloaded again on import.</summary>
    NexusMods,

    /// <summary>Stored in the package, together with the records in <see cref="PackageLibraryItem.Entities"/>.</summary>
    Embedded,
}

/// <summary>
/// A library item that a mod in the loadout was installed from.
/// </summary>
[PublicAPI]
public record PackageLibraryItem
{
    /// <summary>Id of the library item on the exporting machine.</summary>
    public required ulong Id { get; init; }

    /// <summary>Display name.</summary>
    public required string Name { get; init; }

    /// <summary>Where it came from.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public required PackageLibraryItemSource Source { get; init; }

    /// <summary>xxHash3 of the archive, if the item is a file.</summary>
    public ulong? Hash { get; init; }

    /// <summary>Size of the archive, if the item is a file.</summary>
    public ulong? Size { get; init; }

    /// <summary>Nexus Mods game id, for <see cref="PackageLibraryItemSource.NexusMods"/>.</summary>
    public uint? NexusGameId { get; init; }

    /// <summary>Nexus Mods mod id, for <see cref="PackageLibraryItemSource.NexusMods"/>.</summary>
    public uint? NexusModId { get; init; }

    /// <summary>Nexus Mods file id, for <see cref="PackageLibraryItemSource.NexusMods"/>.</summary>
    public uint? NexusFileId { get; init; }

    /// <summary>Records of the item and the files inside it, for <see cref="PackageLibraryItemSource.Embedded"/>.</summary>
    public List<PackageEntity>? Entities { get; init; }
}

/// <summary>
/// A file stored in the package.
/// </summary>
[PublicAPI]
public record PackageBlob(ulong Hash, ulong Size);

/// <summary>
/// A collection that the loadout contains.
/// </summary>
/// <param name="Name">Display name.</param>
/// <param name="Slug">Slug on Nexus Mods, for a Nexus Mods collection.</param>
/// <param name="Revision">Revision number, for a Nexus Mods collection.</param>
/// <param name="Link">For a Nexus Mods collection: the records outside the loadout it points to, so an import can point it at the same revision on another machine.</param>
[PublicAPI]
public record PackageCollection(string Name, string? Slug, ulong? Revision, PackageCollectionLink? Link = null);

/// <summary>
/// Record ids (on the exporting machine) of what a Nexus Mods collection in the loadout points to.
/// </summary>
/// <param name="Group">The collection's record in <see cref="LoadoutPackageManifest.Entities"/>.</param>
/// <param name="Collection">The collection's information record.</param>
/// <param name="RevisionEntity">The revision's record.</param>
/// <param name="LibraryFile">The downloaded collection archive.</param>
/// <param name="Downloads">Every mod the revision lists, with its position in the revision.</param>
[PublicAPI]
public record PackageCollectionLink(ulong Group, ulong Collection, ulong RevisionEntity, ulong LibraryFile, List<PackageCollectionDownload> Downloads);

/// <summary>
/// A mod listed by a Nexus Mods collection revision.
/// </summary>
/// <param name="Entity">Its record id on the exporting machine.</param>
/// <param name="Index">Its position in the revision's mod list.</param>
[PublicAPI]
public record PackageCollectionDownload(ulong Entity, int Index);
