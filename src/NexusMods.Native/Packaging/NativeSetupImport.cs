using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.Packaging;

/// <summary>
/// An attribute of this machine's database.
/// </summary>
[PublicAPI]
public record ImportAttribute(string Name, ushort Id, byte Tag);

/// <summary>
/// A record the setup points to that already exists on this machine.
/// </summary>
/// <param name="From">Its id on the exporting machine.</param>
/// <param name="To">Its id here.</param>
[PublicAPI]
public record ImportExternalId(ulong From, ulong To);

/// <summary>
/// Names of the attributes the planner treats specially.
/// </summary>
/// <param name="SortOrderParent">The owner of a load order (a number, not a reference).</param>
/// <param name="SortOrderType">The kind of a load order.</param>
/// <param name="SortOrderItemParent">The load order an item belongs to.</param>
/// <param name="FileHash">The contents of a loadout file.</param>
/// <param name="CollectionReadOnly">Whether a collection is read-only.</param>
/// <param name="NexusCollectionNamespace">The namespace of a Nexus Mods collection's link.</param>
/// <param name="SetOnImport">Loadout attributes set fresh for this machine.</param>
/// <param name="TargetPath">Where a file goes in the game folder.</param>
/// <param name="NexusLibraryItemNamespace">The namespace of a library item's link to its file on Nexus Mods.</param>
/// <param name="LibraryItemName">The name of a library item.</param>
/// <param name="SharedCollectionNamespace">The namespace of the link of a collection shared from the app.</param>
/// <param name="LoadoutItemName">The name of a mod or collection in the loadout.</param>
[PublicAPI]
public record ImportSpecialAttributes(
    string SortOrderParent,
    string SortOrderType,
    string SortOrderItemParent,
    string FileHash,
    string CollectionReadOnly,
    string NexusCollectionNamespace,
    IReadOnlyList<string> SetOnImport,
    string TargetPath,
    string NexusLibraryItemNamespace,
    string LibraryItemName,
    string SharedCollectionNamespace,
    string LoadoutItemName);

/// <summary>
/// A record id inside a value that the caller fills in: the 8 bytes at <paramref name="Offset"/> become the new id of
/// the setup's record <paramref name="Id"/>.
/// </summary>
[PublicAPI]
public record ImportRefSlot(int Offset, ulong Id);

/// <summary>
/// One value to write.
/// </summary>
/// <param name="A">This machine's attribute id.</param>
/// <param name="Tag">The value type.</param>
/// <param name="V">The value, with ids of existing records already translated.</param>
/// <param name="Refs">Ids of records written by the import, to fill in.</param>
[PublicAPI]
public record ImportDatom(ushort A, byte Tag, byte[] V, IReadOnlyList<ImportRefSlot>? Refs);

/// <summary>
/// One record to write.
/// </summary>
/// <param name="Id">The record's id in the setup.</param>
/// <param name="MakeEditable">It was a Nexus Mods collection that lost its link; write it as an editable local collection.</param>
[PublicAPI]
public record ImportRecord(ulong Id, IReadOnlyList<ImportDatom> Datoms, bool MakeEditable);

/// <summary>
/// A load order of the setup.
/// </summary>
/// <param name="Id">Its id in the setup.</param>
/// <param name="TypeId">The 16 bytes of the load order kind's GUID.</param>
/// <param name="Owner">The owner's id in the setup.</param>
/// <param name="OwnerKind">0 = the loadout, 1 = a collection.</param>
/// <param name="Items">The order's items.</param>
[PublicAPI]
public record ImportLoadOrder(ulong Id, byte[] TypeId, ulong Owner, ulong OwnerKind, IReadOnlyList<ImportRecord> Items);

/// <summary>
/// What an import writes, planned by <see cref="NativeSetupImport.Plan"/>.
/// </summary>
/// <param name="Records">Records written in one transaction.</param>
/// <param name="LoadOrders">Load orders, written after the records.</param>
/// <param name="FileHashes">Every distinct file content the loadout's files need.</param>
/// <param name="Warnings">Messages for the user.</param>
[PublicAPI]
public record ImportPlan(IReadOnlyList<ImportRecord> Records, IReadOnlyList<ImportLoadOrder> LoadOrders, IReadOnlyList<ulong> FileHashes, IReadOnlyList<string> Warnings);

/// <summary>
/// Plans the import of a <c>.lpd</c> setup file, done by the Rust library (<c>native/lilypad_core/src/import.rs</c>).
/// </summary>
[PublicAPI]
public static class NativeSetupImport
{
    /// <summary>
    /// Checks the manifest's format version.
    /// </summary>
    /// <exception cref="NativeCallException">The manifest is damaged or from a format version this build doesn't read; the message is for the user.</exception>
    public static void CheckVersion(string manifest, int formatVersion)
    {
        LilypadCore.ImportCheckVersion(JsonSerializer.SerializeToUtf8Bytes(new VersionRequest(manifest, formatVersion), SetupFingerprint.JsonOptions));
    }

    /// <summary>
    /// Plans the import: the records to write, with values translated for this machine.
    /// </summary>
    /// <param name="manifest"><c>manifest.json</c> of the setup file.</param>
    /// <param name="formatVersion">The format version this build reads.</param>
    /// <param name="attributes">This machine's attributes for the names the manifest uses.</param>
    /// <param name="embeddedLibraryItems">Library items stored in the setup that must be created.</param>
    /// <param name="external">Records that already exist here.</param>
    /// <param name="special">Names of the attributes the planner treats specially.</param>
    /// <param name="windowsFileNames">This machine runs Windows: file paths with characters Windows refuses in a file
    /// name are renamed (each such character becomes <c>_</c>), with a warning per file.</param>
    /// <param name="knownLocations">The ids of the locations the game has here. Files in other locations are left out,
    /// with a warning.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="NativeCallException">The manifest is damaged or from a format version this build doesn't read.</exception>
    public static ImportPlan Plan(
        string manifest,
        int formatVersion,
        IReadOnlyList<ImportAttribute> attributes,
        IReadOnlyList<ulong> embeddedLibraryItems,
        IReadOnlyList<ImportExternalId> external,
        ImportSpecialAttributes special,
        bool windowsFileNames,
        IReadOnlyList<ushort> knownLocations,
        CancellationToken cancellationToken)
    {
        var request = JsonSerializer.SerializeToUtf8Bytes(
            new PlanRequest(manifest, formatVersion, attributes, embeddedLibraryItems, external, special, windowsFileNames, knownLocations),
            SetupFingerprint.JsonOptions);
        var json = LilypadCore.ImportPlan(request, cancellationToken);
        var plan = JsonSerializer.Deserialize<NativePlan>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");
        return new ImportPlan(plan.Records, plan.LoadOrders, plan.FileHashes, plan.Warnings);
    }

    private record VersionRequest(string Manifest, int FormatVersion);

    private record PlanRequest(
        string Manifest,
        int FormatVersion,
        IReadOnlyList<ImportAttribute> Attributes,
        IReadOnlyList<ulong> EmbeddedLibraryItems,
        IReadOnlyList<ImportExternalId> External,
        ImportSpecialAttributes Special,
        bool WindowsFileNames,
        IReadOnlyList<ushort> KnownLocations);

    private record NativePlan(List<ImportRecord> Records, List<ImportLoadOrder> LoadOrders, List<ulong> FileHashes, List<string> Warnings);
}
