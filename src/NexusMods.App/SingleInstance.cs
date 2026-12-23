using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using NexusMods.App.Commandline;
using NexusMods.SingleProcess;
using Spectre.Console;

namespace NexusMods.App;

/// <summary>
/// The state of the copy of the app that was running before this process.
/// </summary>
internal enum RunningCopyState
{
    /// <summary>
    /// No other copy is running.
    /// </summary>
    None,

    /// <summary>
    /// Another copy is running and accepts commands.
    /// </summary>
    Ready,

    /// <summary>
    /// Another copy is running, but doesn't accept commands and couldn't be closed.
    /// </summary>
    Stuck,
}

/// <summary>
/// Makes sure only one copy of the app uses the database: the first one becomes the main process, later ones talk to it.
/// </summary>
internal sealed class SingleInstance
{
    // A start can include a long database migration
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShowWindowTimeout = StatusVerbs.WindowTimeout + TimeSpan.FromSeconds(10);

    private readonly ILogger _logger;
    private readonly SyncFile _syncFile;
    private readonly CliClient _client;

    public SingleInstance(ILogger<SingleInstance> logger, SyncFile syncFile, CliClient client)
    {
        _logger = logger;
        _syncFile = syncFile;
        _client = client;
    }

    /// <summary>
    /// The id of an earlier copy that stopped responding and was closed.
    /// </summary>
    public int? ClosedProcessId { get; private set; }

    /// <summary>
    /// Makes this process the main process, unless another copy is running. Returns the state of that copy.
    /// </summary>
    public async Task<RunningCopyState> TryBecomeMain()
    {
        while (true)
        {
            var state = await CheckRunningCopy();
            if (state is not RunningCopyState.None) return state;

            // Port 0: this process doesn't accept commands yet. If another copy was faster, look at that one.
            if (_syncFile.TrySetMain(port: 0)) return RunningCopyState.None;
        }
    }

    /// <summary>
    /// Looks for a running copy. Waits while it is starting or closing, and ends it if it doesn't respond.
    /// </summary>
    public async Task<RunningCopyState> CheckRunningCopy()
    {
        var sw = Stopwatch.StartNew();
        var (process, port) = _syncFile.GetSyncInfo();
        while (process is not null && port == 0)
        {
            if (sw.Elapsed > StartTimeout) return RunningCopyState.Stuck;
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            (process, port) = _syncFile.GetSyncInfo();
        }

        if (process is null) return RunningCopyState.None;

        try
        {
            var quietConsole = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(TextWriter.Null) });
            var exitCode = await _client.ExecuteCommand([StatusVerbs.HeartbeatCommand], quietConsole).WaitAsync(HeartbeatTimeout);
            if (exitCode == 0) return RunningCopyState.Ready;

            // It ended the connection: it is closing, and may still be writing its database
            if (await WaitForExit(process, CloseTimeout)) return RunningCopyState.None;
        }
        catch (SocketException)
        {
            // Nothing listens on the port any more: it is closing too
            if (await WaitForExit(process, CloseTimeout)) return RunningCopyState.None;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "The running copy (process {Pid}, port {Port}) doesn't respond", process.Id, port);
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to close the running copy (process {Pid})", process.Id);
            return process.HasExited ? RunningCopyState.None : RunningCopyState.Stuck;
        }

        if (!await WaitForExit(process, KillTimeout)) return RunningCopyState.Stuck;
        ClosedProcessId = process.Id;
        return RunningCopyState.None;
    }

    /// <summary>
    /// Used by a start that would open the app while a copy is running already. Brings the window of that copy to the
    /// front, or tells the user why nothing was started. Returns the exit code of this process.
    /// </summary>
    public async Task<int> HandOver(StartupMode startupMode, RunningCopyState state)
    {
        if (state is RunningCopyState.Stuck)
        {
            Tell("Lilypad Mod Manager is already running, but it doesn't respond. Close it and try again.", startupMode);
            return 1;
        }

        if (!startupMode.ShowUI || startupMode.ExecuteCli)
        {
            Tell("Lilypad Mod Manager is already running. Close it first, or run the command without as-main.", startupMode);
            return 1;
        }

        try
        {
            // Windows only lets the process that the user just started pass the focus on
            if (OperatingSystem.IsWindows() && _syncFile.GetSyncInfo().Process is { } process)
                AllowSetForegroundWindow(process.Id);

            var exitCode = await _client.ExecuteCommand([StatusVerbs.ShowWindowCommand]).WaitAsync(ShowWindowTimeout);
            if (exitCode == 0) return 0;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to show the window of the running copy");
        }

        Tell("Lilypad Mod Manager is already running, but its window couldn't be shown.", startupMode);
        return 1;
    }

    private static async Task<bool> WaitForExit(Process process, TimeSpan timeout)
    {
        using var source = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(source.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static void Tell(string message, StartupMode startupMode)
    {
        Console.Error.WriteLine(message);

        // Started from a shortcut there is no console to read
        const uint iconInformation = 0x40;
        if (OperatingSystem.IsWindows() && startupMode is { ShowUI: true, ExecuteCli: false })
            MessageBoxW(0, message, "Lilypad Mod Manager", iconInformation);
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint window, string text, string caption, uint type);
}
