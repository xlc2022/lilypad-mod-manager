using System.Diagnostics;
using CliWrap;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Backend.OS;
using NexusMods.Backend.RuntimeDependency;
using NexusMods.Paths;
using NexusMods.Sdk;
using NSubstitute;

namespace NexusMods.CrossPlatform.Tests;

public class LinuxInteropTests
{
    [SkippableFact]
    public async Task LinksAreRegisteredWhenTheMimeCacheCantBeUpdated()
    {
        Skip.IfNot(OperatingSystem.IsLinux());

        var commands = new List<string>();
        var runner = Substitute.For<IProcessRunner>();
        runner.RunAsync(Arg.Any<Command>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var command = call.Arg<Command>();
            commands.Add(command.TargetFilePath);
            return command.TargetFilePath == "update-desktop-database"
                ? throw new System.ComponentModel.Win32Exception("No such file or directory")
                : Task.FromResult(new CommandResult(0, DateTimeOffset.Now, DateTimeOffset.Now));
        });

        var fileSystem = new InMemoryFileSystem(OSInformation.FakeUnix);
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IFileSystem>(fileSystem)
            .AddSingleton<IOSInformation>(OSInformation.Shared)
            .AddSingleton(runner)
            .AddSingleton<XdgSettingsDependency>()
            .AddSingleton<UpdateDesktopDatabaseDependency>()
            .BuildServiceProvider();

        await new LinuxInterop(services).RegisterUriSchemeHandler("nxm", setAsDefaultHandler: true, CancellationToken.None);

        commands.Should().Equal("update-desktop-database", "xdg-settings");
    }

    [SkippableFact]
    public async Task AFailedDesktopPortalConnectionDoesNotHoldUpTheNextOne()
    {
        Skip.IfNot(OperatingSystem.IsLinux());

        const string variable = "DBUS_SESSION_BUS_ADDRESS";
        var previous = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "unix:path=/nonexistent/bus");
        try
        {
            await using var wrapper = new DesktopPortalConnectionManagerWrapper();
            await Connect();

            var sw = Stopwatch.StartNew();
            await Connect();
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

            async Task Connect() => (await wrapper.Awaiting(x => x.GetInstance()).Should().ThrowAsync<Exception>())
                .Which.Should().NotBeOfType<TimeoutException>();
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }
}
