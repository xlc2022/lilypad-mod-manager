using System.CommandLine;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Cli;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.SingleProcess;

/// <summary>
/// Command handler for linking a verb definition to the parser
/// </summary>
/// <param name="getters"></param>
/// <param name="methodInfo"></param>
internal class CommandHandler(IServiceProvider serviceProvider, List<Func<ParseResult, CliInvocationConfiguration, object?>> getters, MethodInfo methodInfo)
{
    public async Task<int> InvokeAsync(ParseResult result)
    {
        var invocation = (CliInvocationConfiguration)result.InvocationConfiguration;
        try
        {
            // Resolve all the parameters
            var args = GC.AllocateUninitializedArray<object?>(getters.Count);
            for (var i = 0; i < getters.Count; i++)
            {
                args[i] = getters[i](result, invocation);
            }

            // Invoke the method
            return await (Task<int>)methodInfo.Invoke(null, args)!;
        }
        catch (Exception ex)
        {
            serviceProvider.GetRequiredService<ILogger<CommandHandler>>().LogError(ex, "An error occurred while executing the command {0}", methodInfo.Name);
            await invocation.Renderer.Error(ex, "An error occurred while executing the command");
            return -1;
        }
    }
}
