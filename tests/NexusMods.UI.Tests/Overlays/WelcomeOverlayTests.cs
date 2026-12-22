using FluentAssertions;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.App.UI.Overlays;
using NexusMods.Sdk;
using NexusMods.Sdk.Settings;
using NexusMods.UI.Sdk;
using NSubstitute;

namespace NexusMods.UI.Tests.Overlays;

public class WelcomeOverlayTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task LoggingIn_MakesRoomForTheLoginOverlay()
    {
        var loginManager = Substitute.For<ILoginManager>();
        loginManager.IsLoggedInObservable.Returns(System.Reactive.Linq.Observable.Return(false));
        loginManager.LoginAsync(Arg.Any<CancellationToken>()).Returns(new TaskCompletionSource().Task);

        await OnUi(() =>
        {
            var controller = new OverlayController();
            var welcome = new WelcomeOverlayViewModel(Substitute.For<IOSInterop>(), Substitute.For<ISettingsManager>(), loginManager, Substitute.For<IWindowNotificationService>());
            controller.Enqueue(welcome);
            controller.CurrentOverlay.Should().BeSameAs(welcome);

            using var activation = welcome.Activator.Activate();
            welcome.CommandLogIn.Execute(R3.Unit.Default);

            _ = loginManager.Received(1).LoginAsync(Arg.Any<CancellationToken>());
            controller.CurrentOverlay.Should().BeNull();
        });
    }
}
