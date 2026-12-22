using System.Reactive;
using System.Reactive.Linq;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.App.UI.Controls.Navigation;
using NexusMods.App.UI.Extensions;
using NexusMods.App.UI.Helpers;
using NexusMods.App.UI.Resources;
using NexusMods.App.UI.Windows;
using NexusMods.App.UI.WorkspaceSystem;
using NexusMods.Collections;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Jobs;
using NexusMods.UI.Sdk;
using NexusMods.UI.Sdk.Icons;
using ReactiveUI;

namespace NexusMods.App.UI.LeftMenu.Items;

public class CollectionRevisionLeftMenuItemViewModel : LeftMenuItemWithRightIconViewModel
{
    private readonly CollectionRevisionMetadataId _collectionRevisionMetadataId;
    private readonly CollectionDownloader _collectionDownloader;
    private readonly IWindowNotificationService _notificationService;
    private readonly IWindowManager _windowManager;
    private readonly IConnection _connection;
    private readonly IWorkspaceController _workspaceController;
    private readonly IJobMonitor _jobMonitor;

    public CollectionRevisionLeftMenuItemViewModel(
        IWorkspaceController workspaceController,
        WorkspaceId workspaceId,
        PageData pageData,
        CollectionRevisionMetadata.ReadOnly revision,
        IServiceProvider serviceProvider) : base(workspaceController, workspaceId, pageData)
    {
        _workspaceController = workspaceController;
        _collectionRevisionMetadataId = revision;
        _collectionDownloader = serviceProvider.GetRequiredService<CollectionDownloader>();
        _notificationService = serviceProvider.GetRequiredService<IWindowNotificationService>();
        _windowManager = serviceProvider.GetRequiredService<IWindowManager>();
        _connection = serviceProvider.GetRequiredService<IConnection>();
        _jobMonitor = serviceProvider.GetRequiredService<IJobMonitor>();

        AdditionalContextMenuItems =
        [
            CreateDeleteContextMenuItem(),
        ];
    }

    private IContextMenuItem CreateDeleteContextMenuItem()
    {
        var deleteCommand = CreateDeleteCommand();
        
        return new ContextMenuItem
        {
            Header = Language.CollectionDownloadView_Menu_DeleteCollectionRevision,
            Icon = IconValues.DeleteOutline,
            Command = deleteCommand,
            IsVisible = true,
            Styling = ContextMenuItemStyling.Critical,
        };
    }
    
    private ReactiveCommand<Unit, Unit> CreateDeleteCommand()
    {
        var canExecute = CollectionDeleteHelpers.ObserveCanDeleteRevision(_collectionRevisionMetadataId, _jobMonitor).OnUI();

        return ReactiveCommand.CreateFromTask(async () =>
        {
            var confirmed = await CollectionDeleteHelpers.ShowDeleteRevisionConfirmationDialogAsync(
                _collectionRevisionMetadataId, _connection, _windowManager);
            
            if (!confirmed)
                return;

            try
            {
                await CollectionDeleteHelpers.DeleteRevisionAsync(_collectionRevisionMetadataId, _collectionDownloader, _workspaceController, _connection);
                _notificationService.ShowToast(
                    Language.ToastNotification_Collection_removed,
                    ToastNotificationVariant.Success
                );
            }
            catch (Exception ex)
            {
                _notificationService.ShowToast(
                    $"Failed to delete collection: {ex.Message}",
                    ToastNotificationVariant.Failure
                );
            }
        }, canExecute: canExecute);
    }
}
