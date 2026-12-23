using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using NexusMods.ProxyConsole;
using NexusMods.SingleProcess.Exceptions;
using Spectre.Console;
using Text = NexusMods.Sdk.ProxyConsole.Text;

namespace NexusMods.SingleProcess;

/// <summary>
/// Client helper for connecting to a CliServer and executing commands
/// </summary>
public class CliClient(ILogger<CliClient> logger, SyncFile syncFile, IServiceProvider provider)
{

    /// <summary>
    /// Starts the client process, connecting to the main process and running the console response loop.
    /// Returns the exit code of the command.
    /// </summary>
    public async Task<int> ExecuteCommand(string[] args, IAnsiConsole? console = null)
    {
        var (process, port) = syncFile.GetSyncInfo();
        if (process is null || port == 0)
        {
            throw new NoMainProcessStarted();
        }

        logger.LogInformation("Found main process {ProcessId} listening on port {Port}", process.Id, port);

        using var client = new TcpClient();
        client.NoDelay = true; // Disable Nagle's algorithm to reduce delay.
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            await using var stream = client.GetStream();

            logger.LogDebug("Connected to main process {ProcessId} on port {Port}", process.Id, port);
            return await RunTillCloseAsync(new ConsoleSettings
            {
                Arguments = args,
                Renderer = new SpectreRenderer(console ?? AnsiConsole.Console),
            }, stream);
        }
        catch (SocketException)
        {
            logger.LogWarning("Failed to connect to main process {ProcessId} on port {Port}", process.Id, port);
            throw;
        }
    }

    private async Task<int> RunTillCloseAsync(ConsoleSettings proxy, NetworkStream stream)
    {
        try
        {
            var adaptor = new ClientRendererAdaptor(stream, proxy.Renderer, provider, proxy.Arguments);
            return await adaptor.RunningTask;
        }
        catch (IOException ex)
        {
            logger.LogError(ex, "The connection to the main process was lost before the command was done");
            await proxy.Renderer.RenderAsync(new Text { Template = "The connection to the running app was lost before the command was done.\n" });
            return 1;
        }
    }
}
