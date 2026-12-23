using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.App.UI.Controls.Spine;
using NexusMods.App.UI.Overlays;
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
using NexusMods.UI.Tests.Framework;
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
    public async Task AddedCollection_IsAnnouncedAndALoadoutShownWithoutAnAppliedOne()
    {
        var installation = Provider.GetRequiredService<IGameRegistry>().LocateGameInstallations().First();
        await AddLoadout(installation);
        var revision = await AddCollection("Known game", installation.Game.NexusModsGameId.Value);

        await WithMainWindow(new CliMessages.CollectionAddSucceeded(revision), viewModel =>
        {
            ShouldHaveAnnounced("Known game");

            var context = viewModel.WorkspaceController.ActiveWorkspace.Context.Should().BeOfType<LoadoutContext>().Subject;
            Loadout.Load(Connection.Db, context.LoadoutId).Game.GameId.Should().Be(installation.Game.GameId);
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

        // The real spine fills the left menu, which watches the loadout until the end of all tests.
        // Other tests can have applied a loadout.
        var loadoutManager = Substitute.For<ILoadoutManager>();
        loadoutManager.GetCurrentlyActiveLoadout(Arg.Any<GameInstallation>()).Returns(DynamicData.Kernel.Optional<LoadoutId>.None);

        var services = new OverridingServiceProvider(Provider)
            .With(Substitute.For<ISpineViewModel>())
            .With(loadoutManager);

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

    private async Task AddLoadout(GameInstallation installation)
    {
        var metadata = await Provider.GetRequiredService<ILoadoutManager>().ManageInstallation(installation);

        using var tx = Connection.BeginTransaction();
        _ = new Loadout.New(tx)
        {
            Name = "Not applied",
            ShortName = "A",
            InstallationId = metadata,
            LoadoutKind = LoadoutKind.Default,
            Revision = 0,
            GameVersion = VanityVersion.From("Unknown"),
        };

        await tx.Commit();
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
