using System.Diagnostics;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CliWrap.Exceptions;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Exceptions;
using NexusMods.App.UI.Overlays;
using NexusMods.App.UI.Overlays.Generic.MessageBox.Ok;
using NexusMods.App.UI.Resources;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Loadouts;
using NexusMods.UI.Sdk;
using R3;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Observable = System.Reactive.Linq.Observable;
using ReactiveCommand = ReactiveUI.ReactiveCommand;
using Unit = System.Reactive.Unit;

namespace NexusMods.App.UI.LeftMenu.Items;

public class LaunchButtonViewModel : AViewModel<ILaunchButtonViewModel>, ILaunchButtonViewModel
{
    [Reactive] public LoadoutId LoadoutId { get; set; } = Initializers.LoadoutId;

    [Reactive] public ReactiveUI.ReactiveCommand<Unit, Unit> Command { get; set; }

    public IObservable<bool> IsRunningObservable => _gameRunningTracker.GetWithCurrentStateAsStarting();

    [Reactive] public string Label { get; set; } = Language.LaunchButtonViewModel_LaunchGame_LAUNCH;

    [Reactive] public Percent? Progress { get; set; }

    [Reactive] public bool IsWaitingForGameToStart { get; private set; }

    public ReactiveUI.ReactiveCommand<Unit, Unit> StopWaitingCommand { get; }

    private readonly ILogger<ILaunchButtonViewModel> _logger;
    private readonly IToolManager _toolManager;
    private readonly IConnection _conn;
    private readonly IJobMonitor _monitor;
    private readonly IServiceProvider _serviceProvider;
    private readonly GameRunningTracker _gameRunningTracker;

    public LaunchButtonViewModel(ILogger<ILaunchButtonViewModel> logger, IToolManager toolManager, IConnection conn, IJobMonitor monitor, IServiceProvider serviceProvider, GameRunningTracker gameRunningTracker)
    {
        _logger = logger;
        _toolManager = toolManager;
        _conn = conn;
        _monitor = monitor;
        _serviceProvider = serviceProvider;
        _gameRunningTracker = gameRunningTracker;
        
        this.WhenActivated(cd =>
        {
            _gameRunningTracker.GetWithCurrentStateAsStarting().Subscribe(isRunning =>
            {
                if (isRunning)
                    SetLabelToRunning();
                else
                    SetLabelToLaunch();
            }).DisposeWith(cd);

            GetRunGameTool().IsWaitingForGameToStart.AsSystemObservable()
                .OnUI()
                .Subscribe(isWaiting => IsWaitingForGameToStart = isWaiting)
                .DisposeWith(cd);
        });

        StopWaitingCommand = ReactiveCommand.Create(() => GetRunGameTool().StopWaitingForGameToStart());

        Command = ReactiveCommand.CreateFromObservable(() => Observable.StartAsync(LaunchGame, RxApp.TaskpoolScheduler));
    }

    private IRunGameTool GetRunGameTool() => _toolManager.GetTools(Sdk.Loadouts.Loadout.Load(_conn.Db, LoadoutId)).OfType<IRunGameTool>().First();

    private async Task LaunchGame(CancellationToken token)
    {
        var marker = Sdk.Loadouts.Loadout.Load(_conn.Db, LoadoutId);
        SetLabelToRunning();
        try
        {
            var tool = GetRunGameTool();
            await Task.Run(async () =>
            {
                await _toolManager.RunTool(tool, marker, _monitor, token: token);
            }, token);
        }
        catch (ExecutableInUseException)
        {
            await MessageBoxOkViewModel.ShowGameAlreadyRunningError(_serviceProvider, marker.Installation.Name);
        }
        catch (CannotStartProgramException ex)
        {
            _logger.LogError(ex, "The app can't start the game");
            await MessageBoxOkViewModel.Show(_serviceProvider, Language.LaunchButtonViewModel_LaunchGame_Failed_Title, ex.Message);
        }
        catch (CommandExecutionException ex)
        {
            // not an error: errors in the log get their own window, and the user is told below
            _logger.LogWarning(ex, "Game closed with exit code {ExitCode}", ex.ExitCode);
            var (title, description) = GetLaunchFailureMessage(ex.ExitCode);
            await MessageBoxOkViewModel.Show(_serviceProvider, title, description);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error launching game");
        }
        SetLabelToLaunch();
    }

    /// <summary>
    /// Maps a non-zero game process exit code to the message shown to the user.
    /// </summary>
    internal static (string Title, string Description) GetLaunchFailureMessage(int exitCode)
    {
        const int statusEntryPointNotFound = -1073741511; // 0xC0000139 STATUS_ENTRYPOINT_NOT_FOUND

        if (exitCode == statusEntryPointNotFound)
        {
            return (
                Language.LaunchButtonViewModel_LaunchGame_Failed_Title,
                Language.LaunchButtonViewModel_LaunchGame_EntryPointNotFound_Description
            );
        }

        // The exit code only arrives when the game closes, which can be hours after it started.
        return (
            Language.LaunchButtonViewModel_LaunchGame_ClosedWithError_Title,
            string.Format(Language.LaunchButtonViewModel_LaunchGame_Failed_Description, exitCode)
        );
    }
    private void SetLabelToRunning() => Label = Language.LaunchButtonViewModel_LaunchGame_RUNNING;
    private void SetLabelToLaunch() => Label = Language.LaunchButtonViewModel_LaunchGame_LAUNCH;
}
