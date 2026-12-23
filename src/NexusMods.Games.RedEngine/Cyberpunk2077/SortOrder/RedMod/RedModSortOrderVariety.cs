using System.Reactive.Linq;
using DynamicData;
using DynamicData.Kernel;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.RedEngine.Cyberpunk2077.Extensions;
using NexusMods.Games.RedEngine.Cyberpunk2077.Models;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Paths;
using NexusMods.Sdk.Loadouts;
using OneOf;

namespace NexusMods.Games.RedEngine.Cyberpunk2077.SortOrder;

public class RedModSortOrderVariety : ASortOrderVariety<
    SortItemKey<string>, 
    RedModReactiveSortItem, 
    SortItemLoadoutData<SortItemKey<string>>, 
    SortItemData<SortItemKey<string>> >
{
    private static readonly SortOrderVarietyId StaticVarietyId = SortOrderVarietyId.From(new Guid("9120C6F5-E0DD-4AD2-A99E-836F56796950"));
    
    public override SortOrderVarietyId SortOrderVarietyId => StaticVarietyId;

    public RedModSortOrderVariety(IServiceProvider serviceProvider) : base(serviceProvider) { }

    public override IndexOverrideBehavior IndexOverrideBehavior => IndexOverrideBehavior.SmallerIndexWins;
    
    public override SortOrderUiMetadata SortOrderUiMetadata { get; } = new()
    {
        SortOrderName = "REDmod Load Order",
        OverrideInfoTitle = "Load Order for REDmods in Cyberpunk 2077 - First Loaded Wins",
        OverrideInfoMessage = """
                               Some Cyberpunk 2077 mods use REDmods modules to alter core gameplay elements. If two REDmods modify the same part of the game, the one loaded first will take priority and overwrite changes from those loaded later.
                               For example, the 1st position overwrites the 2nd, the 2nd overwrites the 3rd, and so on.
                               """,
        WinnerIndexToolTip = "First Loaded RedMOD Wins: Items that load first will overwrite changes from items loaded after them.",
        IndexColumnHeader = "Load Order",
        DisplayNameColumnHeader = "REDmod Name",
        EmptyStateMessageTitle = "No REDmods detected",
        EmptyStateMessageContents = "Some mods contain REDmod items that alter core gameplay elements. When detected, they will appear here for load order configuration.",
        LearnMoreUrl = "https://github.com/xlc2022/lilypad-mod-manager/blob/main/docs/users/games/Cyberpunk2077.md#redmod-load-ordering"
    };

    public override async ValueTask<Optional<SortOrderId>> GetOrCreateSortOrderFor(
        LoadoutId loadoutId,
        OneOf<LoadoutId, CollectionGroupId> parentEntity,
        CancellationToken token = default)
    {
        var db = Connection.Db;
        if (!CanKeepSortOrder(db, loadoutId, parentEntity)) return Optional<SortOrderId>.None;
        var existing = GetSortOrderIdFor(parentEntity, db);
        if (existing.HasValue) return existing;

        token.ThrowIfCancellationRequested();

        EntityId orderId = default;
        using var tx = Connection.BeginTransaction();
        tx.Add(parentEntity, (tx, basis, parent) =>
        {
            // Delayed item/collection changes must not create orders for owners that have since been deleted.
            // Check for an existing order here too: an import or a different handler may have just created it.
            if (!CanKeepSortOrder(basis, loadoutId, parent)) return;
            var existing = GetSortOrderIdFor(parent, basis);
            if (existing.HasValue)
            {
                orderId = existing.Value.Value;
                return;
            }

            orderId = tx.TempId();
            tx.Add(orderId, Abstractions.Loadouts.SortOrder.Loadout, loadoutId.Value);
            tx.Add(orderId, Abstractions.Loadouts.SortOrder.ParentEntity, parent);
            tx.Add(orderId, Abstractions.Loadouts.SortOrder.SortOrderTypeId, SortOrderVarietyId.Value);
            tx.Add(orderId, RedModSortOrder.Marker, Null.Instance);
        });

        var result = await tx.Commit();
        return orderId == default(EntityId) ? Optional<SortOrderId>.None : Optional.Some(SortOrderId.From(result[orderId]));
    }

    private static bool CanKeepSortOrder(IDb db, LoadoutId loadoutId, OneOf<LoadoutId, CollectionGroupId> parent)
    {
        var loadout = Loadout.Load(db, loadoutId);
        if (!loadout.IsValid() || loadout.LoadoutKind == LoadoutKind.Deleted) return false;
        return parent.IsT0 || CollectionGroup.Load(db, parent.AsT1).IsValid();
    }

    public override IObservable<IChangeSet<RedModReactiveSortItem, SortItemKey<string>>> GetSortOrderItemsChangeSet(SortOrderId sortOrderId)
    {
        var sortOrder = Abstractions.Loadouts.SortOrder.Load(Connection.Db, sortOrderId);
        if (!sortOrder.IsValid())
            return Observable.Empty<IChangeSet<RedModReactiveSortItem, SortItemKey<string>>>();    
        
        var parentEntity = sortOrder.ParentEntity.Match(
            loadoutId => loadoutId.Value,
            collectionGroupId => collectionGroupId.Value
        );
        var loadoutId = sortOrder.LoadoutId;
        
        // TODO: This is looking up loadout data in the entire lodaout, but if the parent entity is a collection, should we limit the lookup to just that collection?
        // TODO: Use better system to determine winner rather than modGroupId
        var result = RedModExtensions.ObserveRedModSortOrder(Connection, sortOrderId, loadoutId)
            .Transform(row =>
                {
                    var model = new RedModReactiveSortItem(
                        row.SortIndex,
                        RelativePath.FromUnsanitizedInput(row.FolderName),
                        modName: row.ModName ?? row.FolderName,
                        isActive: row.IsEnabled ?? false
                    );

                    if (row.ModGroupId == null) return model;
                    
                    model.ModGroupId = LoadoutItemGroupId.From(row.ModGroupId.Value);
                    var loadoutData = new SortItemLoadoutData<SortItemKey<string>>(
                        model.Key,
                        model.IsActive,
                        model.ModName,
                        model.ModGroupId
                    );
                    model.LoadoutData = loadoutData;
                    
                    return model;
                }
            );
        
        return result;
    }

    public override IReadOnlyList<RedModReactiveSortItem> GetSortOrderItems(SortOrderId sortOrderId, IDb? db)
    {
        var dbToUse = db ?? Connection.Db;
        var sortOrder = Abstractions.Loadouts.SortOrder.Load(dbToUse, sortOrderId);
        if (!sortOrder.IsValid())
            return [];
        
        var optionalCollection = sortOrder.ParentEntity.Match(
            loadoutId => DynamicData.Kernel.Optional<CollectionGroupId>.None,
            collectionGroupId => DynamicData.Kernel.Optional<CollectionGroupId>.Create(collectionGroupId)
        );
        
        var sortingData = RetrieveSortOrder(sortOrderId, dbToUse);
        var loadoutData = RetrieveLoadoutData(sortOrder.LoadoutId, optionalCollection,  dbToUse);
        
        // This reconcile currently removes sort items that are not in the loadout, maybe that isn't desired?
        // TODO: Consider showing items that are missing loadout data instead.
        var reconciled = Reconcile(sortingData, loadoutData);

        return reconciled.Select(tuple =>
            {
                return new RedModReactiveSortItem(
                    tuple.SortedEntry.SortIndex,
                    RelativePath.FromUnsanitizedInput(tuple.SortedEntry.Key.Key),
                    tuple.ItemLoadoutData.ModName,
                    tuple.ItemLoadoutData.IsEnabled
                )
                {
                    ModGroupId = tuple.ItemLoadoutData.ModGroupId,
                    LoadoutData = tuple.ItemLoadoutData,
                };
            }
        ).ToList();
    }

    /// <summary>
    /// Method to get the order to pass to REDMod tool.
    /// </summary>
    public IReadOnlyList<string> GetRedModOrder(LoadoutId loadoutId, Optional<CollectionGroupId> collectionGroupId, IDb? db = null)
    {
        var parentEntity = collectionGroupId.HasValue
            ? OneOf<LoadoutId, CollectionGroupId>.FromT1(collectionGroupId.Value)
            : OneOf<LoadoutId, CollectionGroupId>.FromT0(loadoutId);
        
        var sortOrderId = GetSortOrderIdFor(parentEntity, db);
        if (sortOrderId.HasValue)
        {
            // Return the reconciled order as list of redmod folder names, excluding disabled items
            return GetSortOrderItems(sortOrderId.Value, db)
                .Where(item => item.LoadoutData?.IsEnabled == true) 
                .Select(item => item.Key.Key)
                .ToList();
        }
        
        // There is no SortOrder for this loadout/collection in this Db revision,
        // so we just return the RedMods in the loadout, sorted by ModGroupId and FolderName
        var loadoutData = RetrieveLoadoutData(loadoutId, collectionGroupId, db);
            
        var reconciled = Reconcile([], loadoutData);

        var result = reconciled.Select(tuple =>
            {
                return new RedModReactiveSortItem(
                    tuple.SortedEntry.SortIndex,
                    RelativePath.FromUnsanitizedInput(tuple.SortedEntry.Key.Key),
                    tuple.ItemLoadoutData.ModName,
                    tuple.ItemLoadoutData.IsEnabled
                )
                {
                    ModGroupId = tuple.ItemLoadoutData.ModGroupId,
                    LoadoutData = tuple.ItemLoadoutData,
                };
            }
        ).ToList();
            
        // Return the list of redmod folder names, excluding disabled items
        return result
            .Where(item => item.LoadoutData?.IsEnabled == true)
            .Select(item => item.Key.Key)
            .ToList();
    }

    protected override Action<ITransaction> PrepareSortOrderWrite(
        SortOrderId sortOrderId,
        IReadOnlyList<SortItemData<SortItemKey<string>>> newOrder,
        IDb startingDb,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var entries = startingDb.RetrieveRedModSortableEntries(sortOrderId);
        var idsByFolder = entries.ToLookup(item => item.RedModFolderName);
        var newFolders = newOrder.Select(item => RelativePath.FromUnsanitizedInput(item.Key.Key)).ToArray();
        var foldersToKeep = newFolders.ToHashSet();
        var removed = entries.Where(item => !foldersToKeep.Contains(item.RedModFolderName)).Select(item => item.Id).ToArray();
        var reordered = new List<(EntityId Id, int Index)>();
        var added = new List<(RelativePath Folder, int Index)>();
        for (var index = 0; index < newFolders.Length; index++)
        {
            var folder = newFolders[index];
            if (!idsByFolder.Contains(folder))
            {
                added.Add((folder, index));
                continue;
            }

            foreach (var entry in idsByFolder[folder])
            {
                if (entry.AsSortOrderItem().SortIndex != index) reordered.Add((entry.Id, index));
            }
        }
        token.ThrowIfCancellationRequested();

        return tx =>
        {
            foreach (var id in removed) tx.Delete(id, recursive: false);
            foreach (var (id, index) in reordered) tx.Add(id, SortOrderItem.SortIndex, index);
            foreach (var (folder, index) in added)
            {
                var id = tx.TempId();
                tx.Add(id, SortOrderItem.ParentSortOrder, sortOrderId.Value);
                tx.Add(id, SortOrderItem.SortIndex, index);
                tx.Add(id, RedModSortOrderItem.RedModFolderName, folder);
            }
        };
    }
    
    /// <inheritdoc />
    protected override IReadOnlyList<SortItemData<SortItemKey<string>>> RetrieveSortOrder(SortOrderId sortOrderEntityId, IDb dbToUse)
    {
        return RedModExtensions.RetrieveRedModSortOrderItems(dbToUse, sortOrderEntityId);
    }
    
    /// <inheritdoc />
    protected override IReadOnlyList<SortItemLoadoutData<SortItemKey<string>>> RetrieveLoadoutData(LoadoutId loadoutId, DynamicData.Kernel.Optional<CollectionGroupId> collectionGroupId, IDb? db)
    {
        var dbToUse = db ?? Connection.Db;
        
        // TODO: Move query somewhere else
        // TODO: Update ranking logic to use better criteria than most recently created ModGroupId
        var result = RedModExtensions.RetrieveWinningRedModsInLoadout(dbToUse, loadoutId)
        .Select(row => new SortItemLoadoutData<SortItemKey<string>>(
            new SortItemKey<string>(row.FolderName),
            row.IsEnabled,
            row.ModName,
            row.ModGroupId == 0 ? DynamicData.Kernel.Optional<LoadoutItemGroupId>.None : LoadoutItemGroupId.From(row.Item4)
        ))
        .ToList();
        
        return result;
    }

    /// <inheritdoc />
    protected override IReadOnlyList<(SortItemData<SortItemKey<string>> SortedEntry, SortItemLoadoutData<SortItemKey<string>> ItemLoadoutData)> Reconcile(
        IReadOnlyList<SortItemData<SortItemKey<string>>> sourceSortedEntries, 
        IReadOnlyList<SortItemLoadoutData<SortItemKey<string>>> loadoutDataItems)
    {
        var loadoutItemsDict = loadoutDataItems.ToDictionary(item => item.Key);
    
        // Start with a copy of source items
        var results = new List<(SortItemData<SortItemKey<string>> SortedEntry, SortItemLoadoutData<SortItemKey<string>> ItemLoadoutData)>(sourceSortedEntries.Count);
        var processedKeys = new HashSet<SortItemKey<string>>(sourceSortedEntries.Count);


        foreach (var sortedEntry in sourceSortedEntries)
        {
            // No matching loadout data, skip this entry
            if (!loadoutItemsDict.TryGetValue(sortedEntry.Key, out var loadoutItemData))
                continue;
            
            processedKeys.Add(sortedEntry.Key);

            // Create sort item data from sorted entry and loadout data
            results.Add((sortedEntry, loadoutItemData));
        }
    
        // Add any remaining loadout items that were not in the source sorted entries
        var itemsToAdd = loadoutItemsDict.Values
            .Where(item => !processedKeys.Contains(item.Key))
            .Order(Comparer<SortItemLoadoutData<SortItemKey<string>>>.Create((a, b) =>
            {
                // Sort by ModGroupId descending (newer items in first position), then by Key ascending
                return (a, b) switch
                {
                    (a: { ModGroupId: { HasValue: true } }, b: { ModGroupId: { HasValue: true } }) => b.ModGroupId.Value.Value.CompareTo(a.ModGroupId.Value.Value) != 0
                        ? b.ModGroupId.Value.Value.CompareTo(a.ModGroupId.Value.Value)
                        : string.Compare(a.Key.Key, b.Key.Key, StringComparison.OrdinalIgnoreCase),
                    (a: { ModGroupId: { HasValue: true } }, b: { ModGroupId: { HasValue: false } }) => 1,
                    (a: { ModGroupId: { HasValue: false } }, b: { ModGroupId: { HasValue: true } }) => -1,
                    (a: { ModGroupId: { HasValue: false } }, b: { ModGroupId: { HasValue: false } }) => string.Compare(a.Key.Key, b.Key.Key, StringComparison.OrdinalIgnoreCase),
                };

            })) 
            .Select(loadoutItemData => (
                new SortItemData<SortItemKey<string>>(loadoutItemData.Key, 0), // SortIndex will be updated later
                loadoutItemData
            ));

        // Insert new items at the start, sorted by newest creation order (ModGroupId)
        // For cyberpunk RedMods, lower index wins, so we add new items at the start
        results.InsertRange(0, itemsToAdd);
    
        // Update sort indices
        for (var i = 0; i < results.Count; i++)
        {
            results[i].SortedEntry.SortIndex = i;
        }
    
        return results;
    }
}
