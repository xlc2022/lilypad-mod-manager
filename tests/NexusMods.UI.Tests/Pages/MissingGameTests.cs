using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.App.UI.Controls.LoadoutCard;
using NexusMods.App.UI.Overlays;
using NexusMods.App.UI.Pages.MyLoadouts;
using NexusMods.App.UI.Pages.MyLoadouts.GameLoadoutsSectionEntry;
using NexusMods.App.UI.Resources;
using NexusMods.App.UI.WorkspaceSystem;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.UI.Tests.Framework;
using NSubstitute;
using ReactiveUI;

namespace NexusMods.UI.Tests.Pages;

public class MissingGameTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task LoadoutsOfAMissingGameStayListedAndAreMarked()
    {
        var game = Provider.GetRequiredService<Cyberpunk2077Game>();
        var missing = await TestLoadouts.Create(Connection, game, TestLoadouts.MissingStore, name: "On the unmounted drive");
        var found = await TestLoadouts.Create(Connection, game, GameStore.Unknown, name: "On this drive");

        var page = await OnUi(() =>
        {
            var viewModel = Provider.GetRequiredService<IMyLoadoutsViewModel>();
            viewModel.Activator.Activate();
            return Task.FromResult(viewModel);
        });

        var foundHeading = string.Format(Language.MyLoadoutsGameSectionHeading, Cyberpunk2077Game.DisplayName);
        var missingHeading = string.Format(Language.Loadout_GameNotFound__0_, foundHeading);

        await EventuallyOnUi(() =>
        {
            FindSection(missing).HeadingText.Should().Be(missingHeading);
            FindSection(missing).CardViewModels.OfType<ICreateNewLoadoutCardViewModel>().Should().BeEmpty("a loadout can't be created without the game");

            FindSection(found).HeadingText.Should().Be(foundHeading);
            FindSection(found).CardViewModels.OfType<ICreateNewLoadoutCardViewModel>().Should().ContainSingle();
        });

        IGameLoadoutsSectionEntryViewModel FindSection(Loadout.ReadOnly loadout) => page.GameSectionViewModels
            .Single(section => section.CardViewModels.OfType<ILoadoutCardViewModel>().Any(card => card.LoadoutName == loadout.Name));
    }

    [Fact]
    public async Task DeletingALoadoutOfAMissingGameTellsTheUserAndKeepsIt()
    {
        var missing = await TestLoadouts.Create(Connection, Provider.GetRequiredService<Cyberpunk2077Game>(), TestLoadouts.MissingStore);

        // The loadout is applied, so deleting it has to restore the game folder first
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(missing.InstallationId, GameInstallMetadata.LastSyncedLoadout, missing.Id);
            await tx.Commit();
        }

        var overlayController = Substitute.For<IOverlayController>();
        var services = new OverridingServiceProvider(Provider).With(overlayController);

        await OnUi(async () =>
        {
            var card = new LoadoutCardViewModel(missing, Connection, services) { VisitLoadoutCommand = ReactiveCommand.Create(() => { }) };
            await card.DeleteLoadoutCommand.Execute().ToTask();
            card.IsDeleting.Should().BeFalse();
        });

        overlayController.ReceivedCalls().Should().NotBeEmpty();
        Loadout.Load(Connection.Db, missing).IsVisible().Should().BeTrue();
    }

    [Fact]
    public async Task WorkspacesOfAMissingGameAreNotRestored()
    {
        var game = Provider.GetRequiredService<Cyberpunk2077Game>();
        var missing = await TestLoadouts.Create(Connection, game, TestLoadouts.MissingStore);
        var found = await TestLoadouts.Create(Connection, game, GameStore.Unknown);

        new LoadoutContext { LoadoutId = missing }.IsValid(Provider).Should().BeFalse();
        new LoadoutContext { LoadoutId = found }.IsValid(Provider).Should().BeTrue();
    }

    [Fact]
    public async Task NothingIsAppliedToAMissingGame()
    {
        var missing = await TestLoadouts.Create(Connection, Provider.GetRequiredService<Cyberpunk2077Game>(), TestLoadouts.MissingStore);

        var status = await Provider.GetRequiredService<ISynchronizerService>().StatusForLoadout(missing);

        (await status.FirstAsync()).Should().Be(LoadoutSynchronizerState.OtherLoadoutSynced);
    }
}
