using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Backend;
using NexusMods.CrossPlatform;
using NexusMods.Games.Generic;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.Games.RedEngine.Tests;

public abstract class ARunGameToolTest<TTest>(ITestOutputHelper helper, GameStore store) : AIsolatedGameTest<TTest, Cyberpunk2077Game>(helper)
{
    private readonly GameStore _store = store;

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddOSInterop()
            .AddRuntimeDependencies()
            .AddGenericGameSupport()
            .AddSingleton<IGameLocator>(s => new UniversalStubbedGameLocator<Cyberpunk2077Game>(
                s,
                s.GetRequiredService<IFileSystem>(),
                s.GetRequiredService<TemporaryFileManager>(),
                stores: [_store])
            {
                LocatorIds = [StubbedFileHasherService.UnknownVersionLocatorId],
            })
            .AddRedEngineGames()
            .AddSingleton<IOSInterop, NothingOpens>();
    }

    protected RunGameTool<Cyberpunk2077Game> Tool => ServiceProvider.GetServices<ITool>().OfType<RunGameTool<Cyberpunk2077Game>>().Single();

    private class NothingOpens : IOSInterop
    {
        public void OpenUri(Uri uri) { }
        public void OpenFile(AbsolutePath filePath) { }
        public void OpenDirectory(AbsolutePath directoryPath) { }
        public void OpenFileInDirectory(AbsolutePath filePath) { }
        public AbsolutePath GetRunningExecutablePath(out string rawPath) => throw new NotSupportedException();
        public ValueTask<FileSystemMount[]> GetFileSystemMounts(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<FileSystemMount?> GetFileSystemMount(AbsolutePath path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask RegisterUriSchemeHandler(string scheme, bool setAsDefaultHandler = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

public class RunSteamGameTests(ITestOutputHelper helper) : ARunGameToolTest<RunSteamGameTests>(helper, GameStore.Steam)
{
    [Fact]
    public async Task WaitingForSteamCanBeStopped()
    {
        if (!OSInformation.Shared.IsLinux) return;
        var loadout = await CreateLoadout();

        // Steam never starts the game, as if the user had declined its prompt
        var running = Tool.Execute(loadout, CancellationToken.None, commandLineArgs: null);
        for (var i = 0; i < 100 && !Tool.IsWaitingForGameToStart.CurrentValue; i++) await Task.Delay(TimeSpan.FromMilliseconds(100));
        Tool.IsWaitingForGameToStart.CurrentValue.Should().BeTrue();

        Tool.StopWaitingForGameToStart();
        await running.WaitAsync(TimeSpan.FromSeconds(30));
        Tool.IsWaitingForGameToStart.CurrentValue.Should().BeFalse();
    }
}

public class RunManuallyAddedGameTests(ITestOutputHelper helper) : ARunGameToolTest<RunManuallyAddedGameTests>(helper, GameStore.ManuallyAdded)
{
    [Fact]
    public async Task ACopyWithoutAStoreSaysWhyItCannotBeStartedOnLinux()
    {
        if (!OSInformation.Shared.IsLinux) return;
        var loadout = await CreateLoadout();

        var start = () => Tool.Execute(loadout, CancellationToken.None, commandLineArgs: null);
        await start.Should().ThrowAsync<CannotStartProgramException>().WithMessage("Cyberpunk2077.exe is a Windows program*");
    }
}
