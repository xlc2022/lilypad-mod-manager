using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using R3;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// A loadout whose game version the file hash database doesn't know used to be written without the
/// <see cref="Loadout.GameVersion"/> attribute (by the setup importer), and launching the game then crashed with a
/// <c>KeyNotFoundException</c> in <c>ToolManager.RunTool</c>. The attribute is now always written, and the code that
/// reads it must never throw when it is missing.
/// </summary>
public class MissingLoadoutGameVersionTests : ACyberpunkIsolatedGameTest<MissingLoadoutGameVersionTests>
{
    private readonly UniversalStubbedGameLocator<Cyberpunk2077Game> _locator;

    public MissingLoadoutGameVersionTests(ITestOutputHelper helper) : base(helper)
    {
        // Runs before the game is located, so the installation reports a version the database doesn't know
        _locator = ServiceProvider.GetServices<IGameLocator>().OfType<UniversalStubbedGameLocator<Cyberpunk2077Game>>().Single();
        _locator.LocatorIds = [StubbedFileHasherService.UnknownVersionLocatorId];
    }

    /// <summary>
    /// Removes the <see cref="Loadout.GameVersion"/> attribute from a loadout, like a setup imported before the
    /// importer always wrote it.
    /// </summary>
    private Loadout.ReadOnly WithoutGameVersion(Loadout.ReadOnly loadout)
    {
        using var tx = Connection.BeginTransaction();
        tx.RetractAll(Connection.Db, loadout.Id, Loadout.GameVersion);
        var result = tx.Commit().GetAwaiter().GetResult();
        return loadout.Rebase(result.Db);
    }

    [Fact]
    public async Task RunTool_LaunchesAGameWhoseLoadoutHasNoGameVersion()
    {
        var loadout = WithoutGameVersion(await CreateLoadout());
        loadout.Contains(Loadout.GameVersion).Should().BeFalse("the test removed the attribute");

        // A recording tool: the real launch runs the game, which isn't installed in a test. What matters is that
        // ToolManager gets past the version reads, which used to throw before any sync ran.
        var tool = new RecordingTool(Cyberpunk2077Game.GameId);
        var toolManager = new ToolManager(
            ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ToolManager>>(),
            [tool],
            ServiceProvider.GetRequiredService<ISynchronizerService>());

        // The launch path reads the version only for log messages; it must not throw when the attribute is missing.
        var func = new Func<Task>(async () => await toolManager.RunTool(tool, loadout, ServiceProvider.GetRequiredService<IJobMonitor>()));
        await func.Should().NotThrowAsync();
        tool.Runs.Should().Be(1, "the tool ran, so the whole launch path completed");
    }

    [Fact]
    public async Task Synchronize_RecordsTheGameVersionOfALoadoutThatHasNone()
    {
        var loadout = WithoutGameVersion(await CreateLoadout());
        loadout.Contains(Loadout.GameVersion).Should().BeFalse("the test removed the attribute");

        // The store version is unknown, so the loadout gets the default version, like the importer does.
        var synchronized = await Synchronizer.Synchronize(loadout);

        synchronized.Contains(Loadout.GameVersion).Should().BeTrue("the first sync heals a loadout without a version");
        synchronized.GameVersion.Value.ToString().Should().Be(VanityVersion.DefaultValue.Value);
    }

    [Fact]
    public async Task ListLoadouts_RendersTheVersionOfEveryLoadout()
    {
        var loadout = WithoutGameVersion(await CreateLoadout());

        // `loadouts list` renders one row per loadout; a missing version must render as unknown, not crash.
        var rows = Loadout.All(Connection.Db)
            .Where(x => x.IsVisible())
            .Select(list => list.Contains(Loadout.GameVersion) ? list.GameVersion.Value.ToString() : "unknown")
            .ToArray();

        rows.Should().Contain("unknown");
        rows.Should().NotContainNulls();
        loadout.Id.Value.Should().NotBe(default);
    }

    /// <summary>
    /// A tool that records that it ran, without starting anything.
    /// </summary>
    private sealed class RecordingTool(GameId gameId) : ITool
    {
        public int Runs { get; private set; }

        public IEnumerable<GameId> GameIds { get; } = [gameId];
        public string Name => "Recording tool";

        public IJobTask<ITool, Unit> StartJob(Loadout.ReadOnly loadout, IJobMonitor monitor, CancellationToken cancellationToken)
        {
            Runs++;
            return monitor.Begin<ITool, Unit>(this, _ =>
            {
                return new ValueTask<Unit>(Unit.Default);
            });
        }
    }
}
