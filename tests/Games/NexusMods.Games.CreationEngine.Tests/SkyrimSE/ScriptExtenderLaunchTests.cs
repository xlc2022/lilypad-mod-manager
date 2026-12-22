using CliWrap;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Backend;
using NexusMods.CrossPlatform;
using NexusMods.Games.Generic;
using NexusMods.Games.TestFramework;
using NexusMods.HyperDuck;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.Games.CreationEngine.Tests.SkyrimSE;

/// <summary>
/// Starting a Steam copy with the script extender on Linux.
/// </summary>
public class ScriptExtenderLaunchTests(ITestOutputHelper outputHelper) : AIsolatedGameTest<ScriptExtenderLaunchTests, CreationEngine.SkyrimSE.SkyrimSE>(outputHelper)
{
    private readonly RecordingRunner _runner = new();

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddOSInterop()
            .AddRuntimeDependencies()
            .AddGenericGameSupport()
            .AddCreationEngine()
            .AddAdapters()
            .AddSingleton<IGameLocator>(s => new UniversalStubbedGameLocator<CreationEngine.SkyrimSE.SkyrimSE>(
                s,
                s.GetRequiredService<IFileSystem>(),
                s.GetRequiredService<TemporaryFileManager>(),
                stores: [GameStore.Steam])
            {
                LocatorIds = [StubbedFileHasherService.UnknownVersionLocatorId],
                StoreIdentifier = "489830",
            })
            .AddSingleton<IProcessRunner>(_ => _runner);
    }

    private async Task Launch()
    {
        var loadout = await CreateLoadout();
        await GameInstallation.Locations.ToAbsolutePath(new GamePath(LocationId.Game, "skse64_loader.exe")).WriteAllTextAsync("loader");
        var tool = ServiceProvider.GetServices<ITool>().OfType<RunGameTool<CreationEngine.SkyrimSE.SkyrimSE>>().Single();
        await tool.Execute(loadout, CancellationToken.None, commandLineArgs: null);
    }

    [Fact]
    public async Task TheLoaderRunsInTheProtonPrefixOfTheGame()
    {
        if (!OSInformation.Shared.IsLinux) return;
        await Launch();
        _runner.Commands.Should().Contain(command => command.Contains("protontricks-launch") && command.Contains("489830") && command.Contains("skse64_loader.exe"));
    }

    [Fact]
    public async Task AMissingProtontricksIsNamed()
    {
        if (!OSInformation.Shared.IsLinux) return;
        _runner.HasProtontricks = false;
        await FluentActions.Awaiting(Launch).Should().ThrowAsync<CannotStartProgramException>().WithMessage("Protontricks is needed*");
    }

    private class RecordingRunner : IProcessRunner
    {
        public bool HasProtontricks { get; set; } = true;
        public List<string> Commands { get; } = [];

        public Task<CommandResult> RunAsync(Command command, bool logOutput = false, CancellationToken cancellationToken = default)
        {
            lock (Commands) Commands.Add($"{command.TargetFilePath} {command.Arguments}");
            return Task.FromResult(new CommandResult(HasProtontricks ? 0 : 1, DateTimeOffset.Now, DateTimeOffset.Now));
        }

        public void Run(Command command, bool logOutput = false) => throw new NotSupportedException();
        public Task RunAsync(System.Diagnostics.Process process, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
