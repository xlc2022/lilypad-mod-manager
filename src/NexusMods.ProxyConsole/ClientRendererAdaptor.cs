using Microsoft.Extensions.DependencyInjection;
using NexusMods.ProxyConsole.Messages;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.ProxyConsole;

/// <summary>
/// Forwards commands from the duplexStream to the console. .Start() must be called to start forwarding.
/// </summary>
public class ClientRendererAdaptor
{
    private readonly Stream _stream;
    private readonly Task<int> _task;
    private readonly IRenderer _renderer;
    private readonly Serializer _serializer;
    private readonly string[] _args;

    /// <summary>
    /// Constructs and adapter and starts forwarding commands from the duplexStream to the console. Arguments are
    /// to be passed to the main process, they can be provided via the args parameter.
    /// </summary>
    /// <param name="duplexStream"></param>
    /// <param name="renderer"></param>
    /// <param name="provider"></param>
    /// <param name="args"></param>
    public ClientRendererAdaptor(Stream duplexStream, IRenderer renderer, IServiceProvider provider, string[]? args = null)
    {
        _stream = duplexStream;
        _renderer = renderer;
        _serializer = new Serializer(duplexStream, provider.GetRequiredService<IEnumerable<IRenderableDefinition>>());
        _args = args ?? Array.Empty<string>();
        _task = Task.Run(ForwardCommands);
    }

    /// <summary>
    /// The task that is forwarding commands from the duplexStream to the console. Its result is the exit code of the
    /// command. It fails with an <see cref="EndOfStreamException"/> if the connection ends without one.
    /// </summary>
    public Task<int> RunningTask => _task;

    private async Task<int> ForwardCommands()
    {
        while(true)
        {
            var msg = await _serializer.ReceiveAsync();

            switch (msg)
            {
                case Render renderable:
                    await _renderer.RenderAsync(renderable.Renderable);
                    break;
                case Clear:
                    await _renderer.ClearAsync();
                    break;
                case ProgramArgumentsRequest:
                    await _serializer.SendAsync(new ProgramArgumentsResponse()
                    {
                        Arguments = _args
                    });
                    break;
                case ProgramExit exit:
                    return exit.ExitCode;

                default:
                    throw new ArgumentOutOfRangeException(nameof(msg));

            }
        }
    }
}
