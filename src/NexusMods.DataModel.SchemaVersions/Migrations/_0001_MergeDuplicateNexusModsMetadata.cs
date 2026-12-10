using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.DatomIterators;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;

namespace NexusMods.DataModel.SchemaVersions.Migrations;

/// <summary>
/// Merges Nexus Mods mod page and file records that describe the same page or file.
/// </summary>
/// <remarks>
/// Downloads that ran in parallel (a setup import starts many at once) could each find no record for their mod page
/// and add one, so one page ended up with several records. The loadout page and the loadout card show one row per
/// mod page record, so the page was listed, and counted, once per record. This keeps the oldest record of each
/// page and each file, points everything at it, and deletes the others.
/// </remarks>
public class _0001_MergeDuplicateNexusModsMetadata : ITransactionalMigration
{
    public static (MigrationId Id, string Name) IdAndName => MigrationId.ParseNameAndId(nameof(_0001_MergeDuplicateNexusModsMetadata));

    private readonly ILogger _logger;

    // Each duplicate record and the record that replaces it.
    private readonly Dictionary<EntityId, EntityId> _replacements = new();

    public _0001_MergeDuplicateNexusModsMetadata(ILogger<_0001_MergeDuplicateNexusModsMetadata> logger)
    {
        _logger = logger;
    }

    public Task Prepare(IDb db)
    {
        _replacements.Clear();

        var pages = 0;
        foreach (var group in NexusModsModPageMetadata.All(db).GroupBy(page => page.Uid))
        {
            var ids = group.Select(page => page.Id).OrderBy(id => id.Value).ToArray();
            foreach (var duplicate in ids.Skip(1)) _replacements[duplicate] = ids[0];
            pages += ids.Length - 1;
        }

        // Files are the same when they have the same id on Nexus Mods and belong to the same (merged) mod page.
        var files = 0;
        foreach (var group in NexusModsFileMetadata.All(db).GroupBy(file => (file.Uid, Page: Replace(file.ModPageId.Value))))
        {
            var ids = group.Select(file => file.Id).OrderBy(id => id.Value).ToArray();
            foreach (var duplicate in ids.Skip(1)) _replacements[duplicate] = ids[0];
            files += ids.Length - 1;
        }

        if (_replacements.Count > 0)
            _logger.LogInformation("Merging {Pages} duplicate mod page record(s) and {Files} duplicate file record(s)", pages, files);

        return Task.CompletedTask;
    }

    public void Migrate(ITransaction tx, IDb db)
    {
        Span<byte> value = stackalloc byte[sizeof(ulong)];
        foreach (var (duplicate, keep) in _replacements)
        {
            foreach (var reference in db.ReferencesTo(duplicate))
            {
                // A duplicate that points at another duplicate is deleted below.
                if (_replacements.ContainsKey(reference.E)) continue;
                if (reference.Prefix.ValueTag != ValueTag.Reference)
                    throw new InvalidOperationException($"Can't merge record {duplicate}: {reference.E} points at it with a value of type {reference.Prefix.ValueTag}.");

                tx.Add(reference.Retract());

                var alreadyThere = db.Get(reference.E).Any(datom => datom.A == reference.A && datom.Prefix.ValueTag == ValueTag.Reference && ReadReference(datom) == keep);
                if (alreadyThere) continue;

                BitConverter.TryWriteBytes(value, keep.Value);
                tx.Add(reference.E, reference.A, ValueTag.Reference, value);
            }

            tx.Delete(duplicate, recursive: false);
        }
    }

    private EntityId Replace(EntityId id) => _replacements.TryGetValue(id, out var keep) ? keep : id;

    private static EntityId ReadReference(Datom datom) => EntityId.From(BitConverter.ToUInt64(datom.ValueSpan));
}
