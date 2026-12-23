using System.Reactive.Linq;
using CliWrap;
using CliWrap.Exceptions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.App.UI;
using NexusMods.App.UI.LeftMenu.Items;
using NexusMods.App.UI.Overlays;
using NexusMods.App.UI.Resources;
using NexusMods.Backend.Jobs;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Loadouts;
using NSubstitute;
using ReactiveUI;
using Xunit;

namespace NexusMods.UI.Tests;

public class LaunchButtonViewModelTests
{
    [Fact]
    public void EntryPointNotFound_names_both_causes_for_any_store()
    {
        var (title, description) = LaunchButtonViewModel.GetLaunchFailureMessage(-1073741511);

        title.Should().Be(Language.LaunchButtonViewModel_LaunchGame_Failed_Title);
        // A fresh install that was never started from its store, or a mod DLL built for another game version.
        description.Should().Contain("license agreement");
        description.Should().Contain("DLL");
        // The launch button serves every game and store, so the message must not assume Steam.
        description.Should().Contain("store's launcher");
    }

    [Fact]
    public void Other_exit_codes_get_the_generic_message()
    {
        var (title, description) = LaunchButtonViewModel.GetLaunchFailureMessage(1);

        // A crash after hours of play ends here too, so the message must not say the game failed to start.
        title.Should().Be(Language.LaunchButtonViewModel_LaunchGame_ClosedWithError_Title);
        description.Should().NotContain("failed to start");
        description.Should().Contain("1");
    }
}

public class LaunchFailureTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task A_game_that_closes_with_an_error_code_shows_only_the_friendly_message()
    {
        var logs = new LogRecorder();
        using var jobMonitor = new JobMonitor(new Logger<JobMonitor>(logs));
        var overlayController = new OverlayController();

        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IOverlayController)).Returns(overlayController);
        services.GetService(typeof(NexusMods.App.UI.Controls.MarkdownRenderer.IMarkdownRendererViewModel))
            .Returns(_ => new NexusMods.App.UI.Controls.MarkdownRenderer.MarkdownRendererViewModel());

        // fails like the process runner does, inside a real job
        var toolManager = Substitute.For<IToolManager>();
        toolManager.GetTools(Arg.Any<Loadout.ReadOnly>()).Returns([new CrashingGame()]);
        toolManager
            .RunTool(Arg.Any<ITool>(), Arg.Any<Loadout.ReadOnly>(), Arg.Any<IJobMonitor>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await call.Arg<ITool>().StartJob(call.Arg<Loadout.ReadOnly>(), jobMonitor, CancellationToken.None);
                return call.Arg<Loadout.ReadOnly>();
            });

        var viewModel = new LaunchButtonViewModel(
            new Logger<ILaunchButtonViewModel>(logs), toolManager, Connection, jobMonitor, services, new GameRunningTracker(jobMonitor));

        var launch = Task.Run(async () => await viewModel.Command.Execute());

        await EventuallyOnUi(() => overlayController.CurrentOverlay.Should().NotBeNull());
        await OnUi(() => overlayController.CurrentOverlay!.Close());
        await launch;

        // the job monitor logs after the job has ended
        await Eventually(() => logs.Levels.Should().HaveCount(2));
        logs.Levels.Should().OnlyContain(level => level == LogLevel.Warning, because: "every logged error gets its own window");
    }

    private class CrashingGame : IRunGameTool
    {
        public IEnumerable<NexusMods.Sdk.Games.GameId> GameIds => [];
        public string Name => "Run the game";
        public R3.ReadOnlyReactiveProperty<bool> IsWaitingForGameToStart { get; } = new R3.ReactiveProperty<bool>(false);
        public void StopWaitingForGameToStart() { }

        public IJobTask<ITool, R3.Unit> StartJob(Loadout.ReadOnly loadout, IJobMonitor monitor, CancellationToken cancellationToken)
        {
            return monitor.Begin<ITool, R3.Unit>(this, _ => throw new CommandExecutionException(Cli.Wrap("game"), 1, "exit code 1"));
        }
    }

    private class LogRecorder : ILoggerFactory, ILogger
    {
        private readonly List<LogLevel> _levels = [];

        public LogLevel[] Levels
        {
            get
            {
                lock (_levels) return _levels.ToArray();
            }
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_levels) _levels.Add(logLevel);
        }

        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }
}
