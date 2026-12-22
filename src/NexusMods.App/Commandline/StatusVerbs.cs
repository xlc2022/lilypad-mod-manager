using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Humanizer;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Cli;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.App.Commandline;


/// <summary>
/// These verbs are used for checking the status of the Nexus Mods App.
/// </summary>
public static class StatusVerbs
{
    // ReSharper disable once UnusedMethodReturnValue.Global
    internal static IServiceCollection AddStatusVerbs(this IServiceCollection services) =>
        services.AddVerb(() => Heartbeat)
            .AddVerb(() => ShowWindow);

    public const string HeartbeatCommand = "heartbeat";
    /// <summary>
    /// Returns the processId and the uptime of the Nexus Mods app process.
    /// </summary>
    /// <param name="renderer"></param>
    /// <returns></returns>
    [Verb(HeartbeatCommand, "Returns how long the app has been running.")]
    private static async Task<int> Heartbeat([Injected] IRenderer renderer)
    {
        var process = Process.GetCurrentProcess();
        
        var startTime = process.StartTime;
        var uptime = DateTime.Now - startTime;
        
        await renderer.TextLine($"ProcessId: {process.Id} Uptime: {uptime.Humanize()}");

        return 0;
    }

    public const string ShowWindowCommand = "show-window";

    /// <summary>
    /// How long to wait for the window of an app that is still starting.
    /// </summary>
    internal static readonly TimeSpan WindowTimeout = TimeSpan.FromSeconds(10);

    [Verb(ShowWindowCommand, "Brings the window of the running app to the front.")]
    private static async Task<int> ShowWindow([Injected] IRenderer renderer, [Injected] CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        Window? window;
        while ((window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow) is null)
        {
            if (sw.Elapsed > WindowTimeout)
            {
                await renderer.TextLine("The running app has no window.");
                return 1;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), token);
        }

        // Only use the dispatcher once there is a window: the first use ties it to the calling thread
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;

            window.Activate();
        }, DispatcherPriority.Normal, token);
        return 0;
    }
}
