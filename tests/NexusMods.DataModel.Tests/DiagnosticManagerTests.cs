using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Diagnostics;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.DataModel.Tests;

public class DiagnosticManagerTests(IServiceProvider provider) : AGameTest<Cyberpunk2077Game>(provider)
{
    private readonly IDiagnosticManager _diagnosticManager = provider.GetRequiredService<IDiagnosticManager>();

    [Fact]
    public async Task ReportsThatTheCheckIsRunningBeforeItsResult()
    {
        var loadout = await CreateLoadout();

        var states = await GetStatesOfFirstCheck(loadout);

        states.First().Should().Be(LoadoutDiagnosticsState.Checking);
        states.Last().Should().Be(LoadoutDiagnosticsState.Completed);
    }

    [Fact]
    public async Task ReportsACheckThatCouldNotRun()
    {
        // A game that isn't there can't be checked
        using var tx = Connection.BeginTransaction();
#pragma warning disable CS0618 // Type or member is obsolete
        var metadata = new GameInstallMetadata.New(tx)
        {
            Path = "/games/missing",
            Name = Cyberpunk2077Game.DisplayName,
            Store = GameStore.EGS,
            GameId = Cyberpunk2077Game.NexusModsGameId.Value,
        };
#pragma warning restore CS0618 // Type or member is obsolete

        var newLoadout = new Loadout.New(tx)
        {
            Name = "Loadout of a missing game",
            ShortName = "A",
            InstallationId = metadata,
            LoadoutKind = LoadoutKind.Default,
            Revision = 0,
            GameVersion = VanityVersion.From("Unknown"),
        };

        var result = await tx.Commit();
        var loadout = result.Remap(newLoadout);

        var states = await GetStatesOfFirstCheck(loadout);

        states.Last().Should().Be(LoadoutDiagnosticsState.Failed);
    }

    private async Task<IList<LoadoutDiagnosticsState>> GetStatesOfFirstCheck(LoadoutId loadoutId)
    {
        return await _diagnosticManager
            .GetLoadoutDiagnostics(loadoutId)
            .Select(result => result.State)
            .TakeUntil(state => state != LoadoutDiagnosticsState.Checking)
            .Timeout(TimeSpan.FromSeconds(60))
            .ToList()
            .ToTask();
    }
}
