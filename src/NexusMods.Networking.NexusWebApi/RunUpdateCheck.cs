using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Networking.ModUpdates;
using NexusMods.Networking.ModUpdates.Mixins;
using NexusMods.Networking.ModUpdates.Traits;
using NexusMods.Networking.NexusWebApi.Errors;
using NexusMods.Networking.NexusWebApi.Extensions;
using NexusMods.Sdk.NexusModsApi;

namespace NexusMods.Networking.NexusWebApi;

/// <summary>
/// Utility class that encapsulates the logic for running the actual update check.
/// </summary>
public static class RunUpdateCheck
{
    /// <summary>
    /// Identifies all mod pages whose information needs refreshed.
    /// </summary>
    public static async Task<PerFeedCacheUpdaterResult<PageMetadataMixin>> CheckForModPagesWhichNeedUpdating(IDb db, INexusApiClient apiClient, IGameDomainToGameIdMappingCache mappingCache, ILogger logger, CancellationToken cancellationToken = default)
    {
        // Extract all GameDomain(s)
        var modPages = PageMetadataMixin.EnumerateDatabaseEntries(db).ToArray();
        var gameIds = modPages.Select(x => (x.GetModPageId().GameId)).Distinct().ToArray();
        
        // Note: The v1Timespan accounts for 1 month minus 5 minutes
        //  - We use 28 days because February is the shortest month at 28.
        //  - Serverside caches for 5 minutes, so we subtract that. 
        var v1Timespan = TimeSpan.FromDays(28).Subtract(TimeSpan.FromMinutes(5));
        var updateResults = new List<ModFeedItemUpdateMixin>();
        var failedGameIds = new HashSet<NexusModsGameId>();

        foreach (var gameId in gameIds)
        {
            try
            {
                // Note (sewer): We need to update to V2 stat.
                var gameDomain = mappingCache[gameId].Value;
                var modUpdates = await apiClient.ModUpdatesAsync(gameDomain, PastTime.Month, cancellationToken);
                updateResults.AddRange(ModFeedItemUpdateMixin.FromUpdateResults(modUpdates.Data, gameId));
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(e, "Couldn't get the list of updated mods for game {GameId}", gameId);
                failedGameIds.Add(gameId);
            }
        }

        // Without the list of its game, a page can't be called up to date
        var updater = new MultiFeedCacheUpdater<PageMetadataMixin>(modPages.Where(page => !failedGameIds.Contains(page.GetModPageId().GameId)).ToArray(), v1Timespan);
        updater.Update(updateResults);

        var result = updater.BuildFlattened(v1Timespan);
        result.FailedItems.AddRange(modPages.Where(page => failedGameIds.Contains(page.GetModPageId().GameId)));
        return result;
    }

    /// <summary>
    /// Updates the metadata for mod pages returned from the <see cref="CheckForModPagesWhichNeedUpdating"/> API call.
    /// Pages that couldn't be updated are added to <see cref="PerFeedCacheUpdaterResult{TUpdateableItem}.FailedItems"/>;
    /// the others are updated regardless.
    /// </summary>
    public static async Task UpdateModFilesForOutdatedPages(
        IDb db,
        ITransaction tx,
        ILogger logger,
        IGraphQlClient graphQlClient,
        PerFeedCacheUpdaterResult<PageMetadataMixin> result,
        CancellationToken cancellationToken)
    {
        // Note(sewer): The semaphore below limits the maximum number of requests to the Nexus API
        // (UpdateModPage) that can be in transit at any time. i.e., We will process max
        // 'semaphoreCount' requests at a time. The number specified in the constructor
        // is the maximum number of requests that can be in transit at any given time.
        // It is completely arbitrary and can be safely changed. If the API ever adds 
        // rate limits, this may need tweaking.
        //
        // When this code is important is if the user doesn't use the App for a long time,
        // i.e. past the cache expiry time. Currently, that's 28 days. Past that point,
        // when checking for an update, all the mod pages will need refreshing; 
        // which will kick in this rate limiter. Otherwise, outside of that, concurrent
        // requests here are very unlikely.
        using var semaphore = new SemaphoreSlim(16);
        var tasks = new List<Task<bool>>();

        // Helper function to process a single mixin with error handling
        async Task<bool> ProcessMixin(SemaphoreSlim sema, PageMetadataMixin mixin)
        {
            var isTaken = false;
            var id = mixin.GetModPageId();
            try
            {
                isTaken = await sema.WaitAsync(Timeout.Infinite, cancellationToken);
                var error = await UpdateModPage(db, tx,
                    graphQlClient,
                    mixin,
                    cancellationToken
                );
                if (error is null) return true;

                logger.LogWarning("Failed to update metadata for Mod (GameID: {Page}, ModId: {ModId}): {Error}", id.GameId, id.ModId, error);
                return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Not a failure: what was fetched so far is still saved
                return true;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Failed to update metadata for Mod (GameID: {Page}, ModId: {ModId})", id.GameId, id.ModId);
                return false;
            }
            finally
            {
                if (isTaken)
                    sema.Release();
            }
        }

        PageMetadataMixin[] mixins = [..result.UndeterminedItems, ..result.OutOfDateItems];
        foreach (var mixin in mixins)
        {
            tasks.Add(ProcessMixin(semaphore, mixin));
        }

        // Wait for all tasks to complete
        var succeeded = await Task.WhenAll(tasks);
        result.FailedItems.AddRange(mixins.Where((_, i) => !succeeded[i]));
    }

    /// <summary>
    /// Returns why the page couldn't be updated, or null if it was.
    /// </summary>
    private static async Task<string?> UpdateModPage(
        IDb db,
        ITransaction tx,
        IGraphQlClient graphQlClient,
        PageMetadataMixin mixin,
        CancellationToken cancellationToken = default)
    {
        var uid = mixin.GetModPageId();
        var pageEntityId = mixin.GetModPageEntityId();

        var modResult = await graphQlClient.QueryMod(uid.ModId, uid.GameId, cancellationToken);
        if (!modResult.TryGetData(out var mod)) return HandleErrors(modResult);

        // Update Mod Files
        var modFilesResult = await graphQlClient.QueryModFiles(uid.ModId, uid.GameId, cancellationToken: cancellationToken);
        if (!modFilesResult.TryGetData(out var modFiles)) return HandleErrors(modFilesResult);

        // Only once everything is there: this also marks the page as up to date
        mod.Resolve(db, tx, setFilesTimestamp: true);
        foreach (var modFile in modFiles)
        {
            modFile.Resolve(db, tx, pageEntityId);
        }

        return null;

        string HandleErrors<TData>(GraphQlResult<TData, NotFound> failedResult) where TData : notnull
        {
            // The page is gone, so there is no point in asking for it again on every check
            if (failedResult.TryGetError(out _)) tx.Add(pageEntityId, NexusModsModPageMetadata.DataUpdatedAt, DateTimeOffset.UtcNow);
            return string.Join("; ", failedResult.Errors.Select(static kv => kv.Value.Message));
        }
    }

    /// <summary>
    /// Returns all files which have a 'newer' date than the current one.
    /// </summary>
    /// <remarks>
    ///     The returned items are returned in descending order, from newest to oldest.
    /// </remarks>
    public static IEnumerable<NexusModsFileMetadata.ReadOnly> GetNewerFilesForExistingFile(IDb db, FileUid fileUid)
    {
        var metadata = NexusModsFileMetadata.FindByUid(db, fileUid).First();
        return GetNewerFilesForExistingFile(metadata);
    } 
    
    /// <summary>
    /// Returns all files which have a 'newer' date than the current one.
    /// </summary>
    /// <remarks>
    ///     The returned items are returned in descending order, from newest to oldest.
    /// </remarks>
    public static IEnumerable<NexusModsFileMetadata.ReadOnly> GetNewerFilesForExistingFile(NexusModsFileMetadata.ReadOnly file) 
        => GetNewerFilesForExistingFile(new ModFileMetadataMixin(file)).Select(x => ((ModFileMetadataMixin)x).Metadata);

    /// <summary>
    /// Returns all files which have a 'newer' date than the current one,
    /// using fuzzy name matching to handle variations in file naming.
    /// </summary>
    /// <remarks>
    ///     The returned items are returned in descending order, from newest to oldest.
    /// </remarks>
    public static IEnumerable<IAmAModFile> GetNewerFilesForExistingFile(IAmAModFile file)
    {
        // Get the normalized name for the current file
        var normalizedName = FuzzySearch.NormalizeFileName(file.Name, file.Version);
        
        // Get all other files from the same mod page
        return file.OtherFilesInSameModPage
            .Where(otherFile => 
                // Must be uploaded later
                // Note(sewer):
                //
                //     In future we might check version too, but this may
                //     be a bit unreliable in cases where versions have
                //     a suffix and non-suffix variants. So these items would
                //     need to be put into a different group/pool to match from.
                //
                //     Because, when mapped to SemVer, the suffix would be
                //     interpreted as a pre-release, and an item without a suffix
                //     may be assumed as a more recent version.
                otherFile.UploadedAt > file.UploadedAt &&
                // Must have matching normalized name
                FuzzySearch.NormalizeFileName(otherFile.Name, otherFile.Version)
                    .Equals(normalizedName, StringComparison.OrdinalIgnoreCase)
            )
            .OrderByDescending(x => x.UploadedAt);
    }

    /// <summary>
    /// Returns all file versions of a given file, including:
    /// - Current (itself) 
    /// - All older versions
    /// - All newer versions
    /// 
    /// Using fuzzy name matching.
    /// </summary>
    public static IEnumerable<NexusModsFileMetadata.ReadOnly> GetAllVersionsForExistingFile(NexusModsFileMetadata.ReadOnly file)
    {
        var mixin = new ModFileMetadataMixin(file);
        var normalizedName = FuzzySearch.NormalizeFileName(file.Name, file.Version);
        // Collect matching versions, include current file, then sort by upload date
        return mixin.OtherFilesInSameModPage
            .Where(f => FuzzySearch.NormalizeFileName(f.Name, f.Version)
                .Equals(normalizedName, StringComparison.OrdinalIgnoreCase))
            .Select(f => ((ModFileMetadataMixin)f).Metadata)
            .Append(file)
            .OrderBy(f => f.UploadedAt);
    }

    /// <summary>
    /// Returns all file versions for a file identified by UID; including itself.
    /// </summary>
    public static IEnumerable<NexusModsFileMetadata.ReadOnly> GetAllVersionsForExistingFile(IDb db, FileUid fileUid)
    {
        var metadata = NexusModsFileMetadata.FindByUid(db, fileUid).First();
        return GetAllVersionsForExistingFile(metadata);
    }
}
