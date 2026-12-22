using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.App.UI.Controls.Spine;
using NexusMods.App.UI.Overlays;
using NexusMods.App.UI.Pages.CollectionDownload;
using NexusMods.App.UI.Resources;
using NexusMods.App.UI.Windows;
using NexusMods.App.UI.WorkspaceSystem;
using NexusMods.CLI;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk;
using NexusMods.Sdk.EventBus;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.NexusModsApi;
using NexusMods.Sdk.Settings;
using NexusMods.UI.Sdk;
using NSubstitute;
using R3;

namespace NexusMods.UI.Tests.Windows;

public class MainWindowMessagesTests(IServiceProvider provider) : AUiTest(provider)
{
    private readonly IWindowNotificationService _notifications = Substitute.For<IWindowNotificationService>();
    private readonly Subject<IEventBusMessage> _messages = new();

    [Fact]
    public async Task AddingACollectionWhileSignedOut_TellsTheUser()
    {
        await WithMainWindow(new CliMessages.CollectionAddFailed(new FailureReason.NotLoggedIn()), _ =>
        {
            _notifications.Received(1).ShowToast(Language.ToastNotification_Download_failed__User_is_not_logged_in, ToastNotificationVariant.Failure);
        });
    }

    [Fact]
    public async Task AddedCollection_IsAnnouncedAndOpenedWithoutAnAppliedLoadout()
    {
        var installation = Provider.GetRequiredService<IGameRegistry>().LocateGameInstallations().First();
        var loadoutId = await AddLoadout(installation);
        var revision = await AddCollection("Known game", installation.Game.NexusModsGameId.Value);

        await WithMainWindow(new CliMessages.CollectionAddSucceeded(revision), viewModel =>
        {
            ShouldHaveAnnounced("Known game");

            var workspace = viewModel.WorkspaceController.ActiveWorkspace;
            workspace.Context.Should().BeOfType<LoadoutContext>().Which.LoadoutId.Should().Be(loadoutId);
            workspace.SelectedPanel.Tabs.Should().ContainSingle(tab => tab.Contents.PageData.Context is CollectionDownloadPageContext);
        });
    }

    [Fact]
    public async Task AddedCollection_IsAnnouncedWithoutAnyLoadout()
    {
        var revision = await AddCollection("Unknown game", NexusModsGameId.From(987655));

        await WithMainWindow(new CliMessages.CollectionAddSucceeded(revision), _ => ShouldHaveAnnounced("Unknown game"));
    }

    private void ShouldHaveAnnounced(string name)
    {
        _notifications.Received(1).ShowToast(string.Format(Language.ToastNotification_Adding_collection____0_, name), ToastNotificationVariant.Success);
    }

    private async Task WithMainWindow(IEventBusMessage message, Action<MainWindowViewModel> check)
    {
        var eventBus = Substitute.For<IEventBus>();
        eventBus.ObserveMessages<CliMessages.CollectionAddStarted>().Returns(_messages.OfType<IEventBusMessage, CliMessages.CollectionAddStarted>());
        eventBus.ObserveMessages<CliMessages.CollectionAddSucceeded>().Returns(_messages.OfType<IEventBusMessage, CliMessages.CollectionAddSucceeded>());
        eventBus.ObserveMessages<CliMessages.CollectionAddFailed>().Returns(_messages.OfType<IEventBusMessage, CliMessages.CollectionAddFailed>());
        eventBus.ObserveMessages<CliMessages.ModDownloadStarted>().Returns(_messages.OfType<IEventBusMessage, CliMessages.ModDownloadStarted>());
        eventBus.ObserveMessages<CliMessages.ModDownloadSucceeded>().Returns(_messages.OfType<IEventBusMessage, CliMessages.ModDownloadSucceeded>());
        eventBus.ObserveMessages<CliMessages.ModDownloadFailed>().Returns(_messages.OfType<IEventBusMessage, CliMessages.ModDownloadFailed>());

        // the real one fills the left menu, which watches the loadout until the end of all tests
        var services = Substitute.For<IServiceProvider>();
        services.GetService(Arg.Any<Type>()).Returns(call => Provider.GetService(call.Arg<Type>()));
        services.GetService(typeof(ISpineViewModel)).Returns(Substitute.For<ISpineViewModel>());

        MainWindowViewModel viewModel = null!;
        IDisposable activation = null!;
        await OnUi(() =>
        {
            viewModel = new MainWindowViewModel(
                services,
                Provider.GetRequiredService<IWindowManager>(),
                new OverlayController(),
                Provider.GetRequiredService<ILoginManager>(),
                eventBus,
                Provider.GetRequiredService<ISettingsManager>(),
                _notifications
            );

            activation = viewModel.Activator.Activate();
            viewModel.WorkspaceController.ChangeOrCreateWorkspaceByContext<HomeContext>(() => DynamicData.Kernel.Optional<PageData>.None);
            _messages.OnNext(message);
        });

        await EventuallyOnUi(() => check(viewModel));
        await OnUi(() => activation.Dispose());
    }

    private async Task<LoadoutId> AddLoadout(GameInstallation installation)
    {
        var metadata = await Provider.GetRequiredService<ILoadoutManager>().ManageInstallation(installation);

        using var tx = Connection.BeginTransaction();
        var loadout = new Loadout.New(tx)
        {
            Name = "Not applied",
            ShortName = "A",
            InstallationId = metadata,
            LoadoutKind = LoadoutKind.Default,
            Revision = 0,
            GameVersion = VanityVersion.From("Unknown"),
        };

        var result = await tx.Commit();
        return result.Remap(loadout).LoadoutId;
    }

    private async Task<CollectionRevisionMetadata.ReadOnly> AddCollection(string name, NexusModsGameId gameId)
    {
        using var tx = Connection.BeginTransaction();
        var collection = tx.TempId();
        tx.Add(collection, CollectionMetadata.Name, name);
        tx.Add(collection, CollectionMetadata.GameId, gameId);

        var revision = tx.TempId();
        tx.Add(revision, CollectionRevisionMetadata.Collection, collection);

        var result = await tx.Commit();
        return CollectionRevisionMetadata.Load(result.Db, result[revision]);
    }
}
