using Avalonia.Controls;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.App.UI.Pages;
using NexusMods.App.UI.Windows;
using NexusMods.CLI;
using NexusMods.Sdk;
using NexusMods.Sdk.EventBus;
using NSubstitute;

namespace NexusMods.UI.Tests.Pages;

public class ProtocolRegistrationTestPageTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task AnswerFromAnotherThread_LetsTheUserStartAgain()
    {
        var eventBus = Provider.GetRequiredService<IEventBus>();
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IEventBus)).Returns(eventBus);
        services.GetService(typeof(IOSInterop)).Returns(Substitute.For<IOSInterop>());

        ProtocolRegistrationTestPageView view = null!;
        ProtocolRegistrationTestPageViewModel viewModel = null!;
        Window window = null!;
        await OnUi(() =>
        {
            viewModel = new ProtocolRegistrationTestPageViewModel(services, Provider.GetRequiredService<IWindowManager>());
            view = new ProtocolRegistrationTestPageView { ViewModel = viewModel };
            window = new Window { Content = view };
            window.Show();
        });

        await EventuallyOnUi(() => view.ButtonStartTest.Command.Should().NotBeNull());
        await OnUi(() => viewModel.CommandStartTest.Execute(R3.Unit.Default));
        await EventuallyOnUi(() =>
        {
            view.ButtonStartTest.IsEffectivelyEnabled.Should().BeFalse();
            view.ButtonStopTest.IsEffectivelyEnabled.Should().BeTrue();
        });

        // links are handled on a background thread
        await Task.Run(() => eventBus.Send(new CliMessages.TestProtocolRegistration(Guid.NewGuid())));

        await EventuallyOnUi(() =>
        {
            viewModel.HasTestResult.Value.Should().BeTrue();
            view.ButtonStartTest.IsEffectivelyEnabled.Should().BeTrue();
            view.ButtonStopTest.IsEffectivelyEnabled.Should().BeFalse();
        });

        await OnUi(() =>
        {
            window.Hide();
            viewModel.Dispose();
        });
    }
}
