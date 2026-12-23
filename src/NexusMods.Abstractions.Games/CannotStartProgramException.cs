using JetBrains.Annotations;

namespace NexusMods.Abstractions.Games;

/// <summary>
/// The app has no way to start the game or a tool on this computer. The message is written for the user.
/// </summary>
[PublicAPI]
public class CannotStartProgramException(string message) : Exception(message)
{
    /// <summary>
    /// A Windows program on Linux, in a game copy whose Proton or Wine setup the app doesn't know.
    /// </summary>
    public static CannotStartProgramException UnknownWineSetup(string programName) => new(
        $"{programName} is a Windows program, and on Linux the app can only start those for games installed with Steam. Your mods are in place: start the game from the launcher you normally use.");
}
