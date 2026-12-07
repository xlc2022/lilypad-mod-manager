using System.Text.Json;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.Collections;

/// <summary>
/// One mod of a collection revision: its record id and its position in the revision's mod list.
/// </summary>
[PublicAPI]
public record CollectionLinkDownload(ulong Entity, int Index);

/// <summary>
/// A Nexus Mods collection as a setup file recorded it, with the record ids of the exporting machine.
/// </summary>
/// <param name="Group">The collection's record in the loadout.</param>
/// <param name="Name">Display name, for messages.</param>
/// <param name="Slug">The collection's slug on Nexus Mods.</param>
/// <param name="Revision">The revision number.</param>
/// <param name="CollectionEntity">Record of the collection.</param>
/// <param name="RevisionEntity">Record of the revision.</param>
/// <param name="LibraryFileEntity">Record of the downloaded collection archive.</param>
/// <param name="Downloads">Every mod the revision lists.</param>
[PublicAPI]
public record ExportedCollectionLink(
    ulong Group,
    string Name,
    string Slug,
    ulong Revision,
    ulong CollectionEntity,
    ulong RevisionEntity,
    ulong LibraryFileEntity,
    IReadOnlyList<CollectionLinkDownload> Downloads);

/// <summary>
/// A collection revision known on this machine, with this machine's record ids.
/// </summary>
/// <param name="LibraryFileEntity">Record of the downloaded collection archive, if it is in the library.</param>
[PublicAPI]
public record LocalCollectionRevision(
    string Slug,
    ulong Revision,
    ulong CollectionEntity,
    ulong RevisionEntity,
    ulong? LibraryFileEntity,
    IReadOnlyList<CollectionLinkDownload> Downloads);

/// <summary>
/// Why a collection could not be re-linked.
/// </summary>
[PublicAPI]
public enum CollectionNotLinkedReason
{
    /// <summary>The revision is not known on this machine.</summary>
    RevisionUnavailable,
    /// <summary>The revision is known but its collection archive is not in the library.</summary>
    ArchiveMissing,
    /// <summary>The revision on this machine lists different mods.</summary>
    DownloadsDiffer,
    /// <summary>Another collection in the same setup translated one of its records differently.</summary>
    Conflict,
}

/// <summary>
/// A collection that stays unlinked.
/// </summary>
/// <param name="Missing">For <see cref="CollectionNotLinkedReason.DownloadsDiffer"/>: how many mods are missing.</param>
[PublicAPI]
public record CollectionNotLinked(ulong Group, string Name, CollectionNotLinkedReason Reason, int Missing);

/// <summary>
/// The result of <see cref="NativeCollectionLink.Plan"/>.
/// </summary>
/// <param name="Ids">Record ids of the exporting machine and the matching ids on this machine, for every re-linked collection.</param>
/// <param name="Linked">Groups of the re-linked collections.</param>
/// <param name="NotLinked">Collections that stay unlinked.</param>
[PublicAPI]
public record CollectionLinkPlan(IReadOnlyDictionary<ulong, ulong> Ids, IReadOnlyList<ulong> Linked, IReadOnlyList<CollectionNotLinked> NotLinked);

/// <summary>
/// Matches the Nexus Mods collections of a setup file with the revisions known on this machine, done by the Rust
/// library (<c>native/lilypad_core/src/collection_link.rs</c>).
/// </summary>
[PublicAPI]
public static class NativeCollectionLink
{
    /// <summary>
    /// Matches by slug, revision number and each mod's position in the revision. A collection is linked completely
    /// or not at all.
    /// </summary>
    /// <exception cref="NativeCallException">The native call failed.</exception>
    public static CollectionLinkPlan Plan(IReadOnlyList<ExportedCollectionLink> exported, IReadOnlyList<LocalCollectionRevision> local)
    {
        var request = JsonSerializer.SerializeToUtf8Bytes(new PlanRequest(exported, local), SetupFingerprint.JsonOptions);
        var json = LilypadCore.CollectionLinkPlan(request);
        var result = JsonSerializer.Deserialize<NativePlan>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");

        var ids = result.Ids.ToDictionary(m => m.From, m => m.To);
        var notLinked = result.NotLinked
            .Select(n => new CollectionNotLinked(n.Group, n.Name, ParseReason(n.Reason.Kind), n.Reason.Missing ?? 0))
            .ToArray();
        return new CollectionLinkPlan(ids, result.Linked, notLinked);
    }

    private static CollectionNotLinkedReason ParseReason(string kind) => kind switch
    {
        "revisionUnavailable" => CollectionNotLinkedReason.RevisionUnavailable,
        "archiveMissing" => CollectionNotLinkedReason.ArchiveMissing,
        "downloadsDiffer" => CollectionNotLinkedReason.DownloadsDiffer,
        "conflict" => CollectionNotLinkedReason.Conflict,
        _ => throw new NativeCallException($"unknown reason `{kind}`"),
    };

    private record PlanRequest(IReadOnlyList<ExportedCollectionLink> Exported, IReadOnlyList<LocalCollectionRevision> Local);

    private record NativeMapping(ulong From, ulong To);

    private record NativeReason(string Kind, [property: JsonPropertyName("missing")] int? Missing);

    private record NativeNotLinked(ulong Group, string Name, NativeReason Reason);

    private record NativePlan(List<NativeMapping> Ids, List<ulong> Linked, List<NativeNotLinked> NotLinked);
}
