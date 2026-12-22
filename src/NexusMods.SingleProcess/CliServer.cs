using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexusMods.ProxyConsole;
using NexusMods.SingleProcess.Exceptions;

namespace NexusMods.SingleProcess;

/// <summary>
/// A long-running service that listens for incoming connections from clients and executes them as if they ran
/// on as CLI command.
/// </summary>
public sealed class CliServer : IHostedService, IDisposable
{
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private CancellationToken Token => _cancellationTokenSource.Token;

    private bool _started;

    private TcpListener? _tcpListener;
    private readonly ConcurrentDictionary<Guid, Task> _runningClients = [];

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<CliServer> _logger;
    private readonly CommandLineConfigurator _configurator;
    private readonly SyncFile _syncFile;

    /// <summary>
    /// Constructor.
    /// </summary>
    public CliServer(
        ILogger<CliServer> logger,
        CommandLineConfigurator configurator,
        SyncFile syncFile,
        IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _configurator = configurator;
        _syncFile = syncFile;
    }
    
    /// <summary>
    /// Starts the CLI server, listening for incoming connections.
    /// This method needs to be called explicitly to start the server.
    /// </summary>
    public async Task StartCliServerAsync()
    {
        if (!_started)
        {
            _started = true;
            await StartTcpListenerAsync();
        }
    }

    private Task StartTcpListenerAsync()
    {
        _tcpListener = new TcpListener(IPAddress.Loopback, 0);
        _tcpListener.Start();
        Task.Run(async () => await StartListeningAsync(), _cancellationTokenSource.Token);
        var port = ((IPEndPoint)_tcpListener.LocalEndpoint).Port;

        if (!_syncFile.TrySetMain(port))
        {
            _logger.LogError("Failed to set main process in shared array, another process is likely running");
            throw new SingleProcessLockException();
        }

        _logger.LogInformation("Started TCP listener on port {Port}", port);
        return Task.CompletedTask;
    }

    private async Task StartListeningAsync()
    {
        while (_started && !_cancellationTokenSource.IsCancellationRequested)
        {
            try
            {
                var found = await _tcpListener!.AcceptTcpClientAsync(Token);
                found.NoDelay = true; // Disable Nagle's algorithm to reduce delay.

                var id = Guid.NewGuid();
                var task = Task.Run(() => HandleClientAsync(id, found), Token);
                _ = _runningClients.GetOrAdd(id, task);

                _logger.LogInformation("Accepted TCP connection from {RemoteEndPoint}", ((IPEndPoint)found.Client.RemoteEndPoint!).Port);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("TCP listener was cancelled, stopping");
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Got an exception while accepting a client connection");
            }
        }
    }

    /// <summary>
    /// Handle a client connection
    /// </summary>
    private async Task HandleClientAsync(Guid id, TcpClient client)
    {
        try
        {
            var stream = client.GetStream();

            var (arguments, renderer) = await ProxiedRenderer.Create(_serviceProvider, stream);

            using var commandSource = CancellationTokenSource.CreateLinkedTokenSource(Token);
            using var watchSource = new CancellationTokenSource();
            var watch = CancelOnDisconnect(stream, commandSource, watchSource.Token);

            int exitCode;
            try
            {
                exitCode = await _configurator.RunAsync(arguments ?? [], renderer, commandSource.Token);
            }
            finally
            {
                await watchSource.CancelAsync();
                await watch;
            }

            await renderer.SendExitCodeAsync(exitCode);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "The connection to a command line client ended before its command was done");
        }
        finally
        {
            client.Dispose();
            _runningClients.Remove(id, out _);
        }
    }

    /// <summary>
    /// Cancels the command when its client is gone. The client sends nothing after the arguments, so this read only
    /// ends when the connection does.
    /// </summary>
    private static async Task CancelOnDisconnect(NetworkStream stream, CancellationTokenSource commandSource, CancellationToken stopWatching)
    {
        try
        {
            _ = await stream.ReadAsync(new byte[1], stopWatching);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (IOException)
        {
            // The client was closed without ending the connection
        }

        await commandSource.CancelAsync();
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_started) return; 

        // Ditch this value and don't wait on it because it otherwise blocks the shutdown even when *no-one* is 
        // waiting on the token
        _ = _cancellationTokenSource.CancelAsync();

        _tcpListener?.Stop();
        await Task.WhenAll(_runningClients.Values.ToArray());
        _started = false;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_started) return;
        _started = false;
        _cancellationTokenSource.Dispose();
        _tcpListener?.Dispose();
    }
}
