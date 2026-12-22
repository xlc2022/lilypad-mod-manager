using System.Reactive.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.App.UI.Dialog;
using NexusMods.App.UI.Dialog.Enums;
using NexusMods.App.UI.Pages.MyGames;
using NexusMods.App.UI.Windows;
using NexusMods.App.UI.Controls.GameWidget;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Sdk.Games;
using NexusMods.UI.Tests.Framework;
using NSubstitute;

namespace NexusMods.UI.Tests.Pages;

public class MyGamesViewModelTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task AFailureToAddTheGameIsReportedAndTheCardCanBeUsedAgain()
    {
        var loadoutManager = Substitute.For<ILoadoutManager>();
        loadoutManager.IsGameVersionKnown(Arg.Any<GameInstallation>()).Returns<ValueTask<bool>>(_ => throw new IOException("The disk can't be read"));

        var windowManager = Substitute.For<IWindowManager>();
        windowManager.ShowDialog(Arg.Any<IDialog>(), Arg.Any<DialogWindowType>()).Returns(Task.FromResult(new StandardDialogResult()));

        await OnUi(async () =>
        {
            var serviceProvider = new OverridingServiceProvider(Provider).With(loadoutManager).With(windowManager);
            var viewModel = ActivatorUtilities.CreateInstance<MyGamesViewModel>(Provider, windowManager, serviceProvider);
            using var activation = viewModel.Activator.Activate();

            var card = viewModel.InstalledGames.Single(card => card.Installation!.Game is Cyberpunk2077Game);
            await card.AddGameCommand.Execute().ToTask();

            card.State.Should().NotBe(GameWidgetState.AddingGame);
            await windowManager.Received(1).ShowDialog(Arg.Any<IDialog>(), Arg.Any<DialogWindowType>());
        });
    }
}
