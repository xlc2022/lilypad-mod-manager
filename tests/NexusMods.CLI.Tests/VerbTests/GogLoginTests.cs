using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.GOG;
using NexusMods.Networking.GOG;
using NexusMods.Sdk.ProxyConsole;
using NSubstitute;

namespace NexusMods.CLI.Tests.VerbTests;

public class GogLoginTests
{
    [Fact]
    public async Task TheSignInStopsWaitingWhenTheCommandIsCancelled()
    {
        var account = Substitute.For<IGogAccount>();
        account.SignInAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return account.Current;
        });

        using var source = new CancellationTokenSource();
        await using var services = new ServiceCollection().AddGOG().BuildServiceProvider();
        var verb = services.GetServices<VerbDefinition>().Single(verb => verb.Name == "gog login");
        var login = (Task<int>)verb.Info.Invoke(null, [new LoggingRenderer(), account, source.Token])!;
        login.IsCompleted.Should().BeFalse();

        await source.CancelAsync();
        await login.Invoking(task => task.WaitAsync(TimeSpan.FromSeconds(10))).Should().ThrowAsync<OperationCanceledException>();
    }
}
