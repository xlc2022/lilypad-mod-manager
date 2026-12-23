using NexusMods.Abstractions.Loadouts;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.CLI.OptionParsers;

/// <summary>
/// Parses a string into an <see cref="ITool"/>
/// </summary>
internal class ToolParser : IOptionParser<ITool>
{
    private readonly ITool[] _tools;

    /// <summary>
    /// DI constructor
    /// </summary>
    /// <param name="tools"></param>
    public ToolParser(IEnumerable<ITool> tools) => _tools = tools.ToArray();


    public bool TryParse(string toParse, out ITool value, out string error)
    {
        var tool = _tools.FirstOrDefault(g => g.Name == toParse);
        value = tool!;
        error = tool is null ? $"Unknown tool: `{toParse}`" : string.Empty;
        return tool is not null;
    }
}
