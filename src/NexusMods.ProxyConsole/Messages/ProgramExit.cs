using MemoryPack;

namespace NexusMods.ProxyConsole.Messages;

/// <summary>
/// The last message of the server: the command is done.
/// </summary>
[MemoryPackable]
public partial class ProgramExit : IMessage
{
    /// <summary>
    /// The exit code of the command.
    /// </summary>
    public required int ExitCode { get; init; }
}
