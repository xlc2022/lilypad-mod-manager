using Avalonia.Threading;
using DynamicData;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.App.UI.Dialog;
using NexusMods.App.UI.Dialog.Enums;
using NexusMods.App.UI.Pages.CollectionDownload;
using NexusMods.App.UI.Pages.LoadoutPage;
using NexusMods.App.UI.Resources;
using NexusMods.App.UI.Windows;
using NexusMods.App.UI.WorkspaceSystem;
using NexusMods.Collections;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Jobs;
using NexusMods.UI.Sdk;
using NexusMods.UI.Sdk.Dialog;
using NexusMods.UI.Sdk.Dialog.Enums;
using R3;
using System.Reactive.Linq;
using SystemObservable = System.Reactive.Linq.Observable;

namespace NexusMods.App.UI.Helpers;

public static class CollectionDeleteHelpers
{
    /// <summary>
    /// Observes whether the collection group can be deleted.
    /// </summary>
    /// <remarks>
    /// Editable collections can only be deleted if there is more than one editable collection.
    /// Nexus collections (read-only) can always be deleted.
    /// </remarks>
    /// <param name="collectionId">The collection group identifier.</param>
    /// <returns>An observable that indicates whether the collection can be deleted.</returns>
    public static IObservable<bool> ObserveCanDeleteCollection(CollectionGroupId collectionId, IConnection connection)
    {
        var group = CollectionGroup.Load(connection.Db, collectionId);
        // Read-only collections can always be removed
        if (group.IsReadOnly)
            return System.Reactive.Linq.Observable.Return(true);
        
        var loadoutId = group.AsLoadoutItemGroup().AsLoadoutItem().LoadoutId;
        
        // Editable collection can only be deleted if they are not the last one
        return CollectionGroup
            .ObserveAll(connection)
            .FilterImmutable(g => g.AsLoadoutItemGroup().AsLoadoutItem().LoadoutId == loadoutId && !g.IsReadOnly)
            .QueryWhenChanged(query => query.Count)
            .ToObservable()
            .Select(count => count > 1)
            .ObserveOnUIThreadDispatcher()
            .AsSystemObservable();
    }

    /// <summary>
    /// Deletes the collection group asynchronously.
    /// </summary>
    /// <remarks>
    /// This takes care of replacing any open pages related to the collection before deletion,
    /// as well as showing a toast notification after deletion.
    /// </remarks>
    /// <param name="collectionId">The collection group identifier.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task DeleteCollectionAsync(
        CollectionGroupId collectionId, 
        ILoadoutManager loadoutManager,
        IWorkspaceController workspaceController,
        IConnection connection, 
        IWindowNotificationService notificationService)
    {
        var group = CollectionGroup.Load(connection.Db, collectionId);
        
        if (group.TryGetAsNexusCollectionLoadoutGroup(out var nexusCollectionGroup))
        {
            // Replace installed nexus collection pages with the collection download pages
            var pageData = new PageData
            {
                FactoryId = CollectionDownloadPageFactory.StaticId,
                Context = new CollectionDownloadPageContext()
                {
                    TargetLoadout = group.AsLoadoutItemGroup().AsLoadoutItem().LoadoutId,
                    CollectionRevisionMetadataId = nexusCollectionGroup.RevisionId,
                },
            };
            
            await Dispatcher.UIThread.InvokeAsync(() =>
                workspaceController.ReplacePages<CollectionLoadoutPageContext>(
                    context => context.GroupId == CollectionGroupId.From(group.Id), pageData)
            );
        } 
        else
        {
            // Replace editable collection pages with new tab pages
            await Dispatcher.UIThread.InvokeAsync(() =>
                workspaceController.ReplacePages<LoadoutPageContext>(
                    context => context.GroupScope == CollectionGroupId.From(group.Id))
            );
        }

        await loadoutManager.RemoveCollection(collectionId);
        notificationService.ShowToast(Language.ToastNotification_Collection_removed);
    }

    /// <summary>
    /// Shows a delete confirmation dialog for the collection.
    /// </summary>
    /// <param name="collectionName">The name of the collection to be deleted.</param>
    /// <param name="windowManager">The window manager to show the dialog.</param>
    /// <returns>True if the user confirms deletion; otherwise, false.</returns>
    public static async Task<bool> ShowDeleteConfirmationDialogAsync(
        string collectionName, 
        IWindowManager windowManager)
    {
        var dialog = CreateDeleteConfirmationDialog(string.Format(Language.Loadout_DeleteCollection_Confirmation_Message, collectionName));

        var result = await windowManager.ShowDialog(dialog, DialogWindowType.Modal);
        return result.ButtonId == ButtonDefinitionId.Accept;
    }

    /// <summary>
    /// Observes whether the collection revision can be deleted: not while it's being downloaded or installed.
    /// </summary>
    public static IObservable<bool> ObserveCanDeleteRevision(CollectionRevisionMetadataId revisionId, IJobMonitor jobMonitor)
    {
        return SystemObservable.CombineLatest(
            jobMonitor.HasActiveJob<DownloadCollectionJob>(job => job.RevisionMetadata.Id == revisionId.Value).StartWith(false),
            jobMonitor.HasActiveJob<InstallCollectionJob>(job => job.RevisionMetadata.Id == revisionId.Value).StartWith(false),
            jobMonitor.HasActiveJob<InstallCollectionDownloadJob>(job => job.Item.CollectionRevisionId == revisionId).StartWith(false),
            static (isDownloading, isInstalling, isInstallingItem) => !isDownloading && !isInstalling && !isInstallingItem
        );
    }

    /// <summary>
    /// The question to ask before deleting a collection revision, with the names of the loadouts that lose the collection.
    /// </summary>
    public static string GetDeleteRevisionMessage(CollectionRevisionMetadata.ReadOnly revision, IDb db)
    {
        var message = string.Format(Language.CollectionDownloadView_DeleteRevision_Message, revision.Collection.Name, revision.RevisionNumber);

        var loadouts = CollectionDownloader.GetLoadoutsWithRevision(revision, db);
        if (loadouts.Length == 0) return message;

        var names = string.Join('\n', loadouts.Select(static loadout => $"- {loadout.Name}"));
        return message + string.Format(Language.CollectionDownloadView_DeleteRevision_AffectedLoadouts, names);
    }

    /// <summary>
    /// Asks the user to confirm deleting a collection revision.
    /// </summary>
    /// <returns>True if the user confirms deletion; otherwise, false.</returns>
    public static async Task<bool> ShowDeleteRevisionConfirmationDialogAsync(
        CollectionRevisionMetadataId revisionId,
        IConnection connection,
        IWindowManager windowManager)
    {
        var db = connection.Db;
        var dialog = CreateDeleteConfirmationDialog(GetDeleteRevisionMessage(CollectionRevisionMetadata.Load(db, revisionId), db));
        var result = await windowManager.ShowDialog(dialog, DialogWindowType.Modal);
        return result.ButtonId == ButtonDefinitionId.Accept;
    }

    /// <summary>
    /// Deletes a collection revision, after replacing every open page that shows it.
    /// </summary>
    public static async Task DeleteRevisionAsync(
        CollectionRevisionMetadataId revisionId,
        CollectionDownloader collectionDownloader,
        IWorkspaceController workspaceController,
        IConnection connection)
    {
        var groupIds = connection.Db.Datoms(NexusCollectionLoadoutGroup.Revision, revisionId)
            .Select(static datom => CollectionGroupId.From(datom.E))
            .ToHashSet();

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            workspaceController.ReplacePages<CollectionDownloadPageContext>(context => context.CollectionRevisionMetadataId == revisionId);
            workspaceController.ReplacePages<CollectionLoadoutPageContext>(context => groupIds.Contains(context.GroupId));
        });

        await collectionDownloader.DeleteRevision(revisionId);
    }

    private static Dialog.Dialog CreateDeleteConfirmationDialog(string text)
    {
        return DialogFactory.CreateStandardDialog(
            title: Language.Loadout_DeleteCollection_Confirmation_Title,
            new StandardDialogParameters
            {
                Text = text,
            },
            buttonDefinitions:
            [
                DialogStandardButtons.Cancel,
                new DialogButtonDefinition(Language.Loadout_DeleteCollection_Confirmation_Delete,
                    ButtonDefinitionId.Accept,
                    ButtonAction.Accept,
                    ButtonStyling.Destructive
                )
            ]
        );
    }
}
