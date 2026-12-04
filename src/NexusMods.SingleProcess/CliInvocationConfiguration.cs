using System.CommandLine;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.SingleProcess;

internal sealed class CliInvocationConfiguration : InvocationConfiguration
{
    public CliInvocationConfiguration(IRenderer renderer, CancellationToken token, TextWriter output)
    {
        Renderer = renderer;
        Token = token;
        Output = output;
        Error = output;
        EnableDefaultExceptionHandler = false;
        ProcessTerminationTimeout = null;
    }

    public IRenderer Renderer { get; }
    public CancellationToken Token { get; }
}
