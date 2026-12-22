using CliWrap;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Diagnostics.Emitters;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Backend;
using NexusMods.CrossPlatform;
using NexusMods.Games.Generic;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.RedEngine.Cyberpunk2077.Emitters;
using NexusMods.Games.RedEngine.Cyberpunk2077.Extensions;
using NexusMods.Games.RedEngine.Cyberpunk2077.SortOrder;
using NexusMods.Games.TestFramework;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.Games.RedEngine.Tests;

/// <summary>
/// REDmods in a Steam copy of the game, on a system without Protontricks.
/// </summary>
public class RedModTests(ITestOutputHelper helper) : AIsolatedGameTest<RedModTests, Cyberpunk2077Game>(helper)
{
    private static readonly GamePath RedModTool = new(LocationId.Game, "tools/redmod/bin/redMod.exe");
    private static readonly GamePath RedModInfo = new(LocationId.Game, "mods/Foo/info.json");
    private static readonly GamePath DeployedTweaks = new(LocationId.Game, "r6/cache/modded/tweakdb.bin");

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
                stores: [GameStore.Steam])
            {
                LocatorIds = [StubbedFileHasherService.UnknownVersionLocatorId],
            })
            .AddRedEngineGames()
            .AddSingleton<IProcessRunner, NothingIsInstalled>();
    }

    private async Task WriteOnDisk(GamePath path)
    {
        var file = GameInstallation.Locations.ToAbsolutePath(path);
        file.Parent.CreateDirectory();
        await file.WriteAllTextAsync("{}");
    }

    private bool IsOnDisk(GamePath path) => GameInstallation.Locations.ToAbsolutePath(path).FileExists;

    [Fact]
    public async Task WhatRedModDeployedIsDeletedWithTheLastRedMod()
    {
        var loadout = await CreateLoadout();
        await WriteOnDisk(RedModInfo);
        await WriteOnDisk(DeployedTweaks);
        loadout = await Synchronizer.Synchronize(loadout);
        IsOnDisk(DeployedTweaks).Should().BeTrue("there is still a REDmod");

        GameInstallation.Locations.ToAbsolutePath(RedModInfo).Delete();
        await Synchronizer.Synchronize(loadout.Rebase());
        IsOnDisk(DeployedTweaks).Should().BeFalse();
    }

    [Fact]
    public async Task ProtontricksIsOnlyAskedForWhenRedModWouldRun()
    {
        var loadout = await CreateLoadout();
        var emitter = Game.DiagnosticEmitters.OfType<MissingProtontricksForRedModEmitter>().Single();
        async Task<int> CountDiagnostics() => await ((ILoadoutDiagnosticEmitter)emitter).Diagnose(loadout, CancellationToken.None).CountAsync();

        (await CountDiagnostics()).Should().Be(0, "there are no REDmods and no REDmod tool");
        await WriteOnDisk(RedModTool);
        (await CountDiagnostics()).Should().Be(0, "there are no REDmods");
        await WriteOnDisk(RedModInfo);
        (await CountDiagnostics()).Should().Be(OSInformation.Shared.IsLinux ? 1 : 0);
    }

    [Fact]
    public async Task RedModsAreReadFromTheGivenRevision()
    {
        var loadout = await CreateLoadout();
        LoadoutItemGroupId group;
        using (var tx = Connection.BeginTransaction())
        {
            var newGroup = AddEmptyGroup(tx, loadout, "Foo");
            AddFile(tx, loadout, newGroup, RedModInfo);
            tx.Add(newGroup, LoadoutItem.Disabled, Null.Instance);
            group = (await tx.Commit())[newGroup];
        }

        var before = Connection.Db;
        await EnableItem(group);

        RedModExtensions.RetrieveWinningRedModsInLoadout(before, loadout).Should().ContainSingle().Which.IsEnabled.Should().BeFalse();
        RedModExtensions.RetrieveWinningRedModsInLoadout(Connection.Db, loadout).Should().ContainSingle().Which.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public Task AnotherGameDoesNotSwitchOffTheLoadOrder()
    {
        var sortOrderManager = InitAndGetSortOrderManager();
        sortOrderManager.GetSortOrderVarieties().Should().NotBeEmpty();

        // What every game does when it is first used
        ServiceProvider.GetRequiredService<SortOrderManager>().RegisterSortOrderVarieties([], Game);
        sortOrderManager.GetSortOrderVarieties().Should().NotBeEmpty();
        return Task.CompletedTask;
    }

    [Fact]
    public void TheFirstRedModWins()
    {
        ServiceProvider.GetRequiredService<RedModSortOrderVariety>().IndexOverrideBehavior.Should().Be(IndexOverrideBehavior.SmallerIndexWins);
    }

    private class NothingIsInstalled : IProcessRunner
    {
        public void Run(Command command, bool logOutput = false) => throw new NotSupportedException();
        public Task RunAsync(System.Diagnostics.Process process, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<CommandResult> RunAsync(Command command, bool logOutput = false, CancellationToken cancellationToken = default)
            => throw new System.ComponentModel.Win32Exception("No such file or directory");
    }
}
