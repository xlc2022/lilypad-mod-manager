using CliWrap;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Games;
using NexusMods.Games.Generic.Dependencies;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Games.Generic;

/// <summary>
/// This is a utility class for executing game tools with additional context.
///
/// Motivation: Depending on the Operating System and/or Store, we may want to inject
/// additional logic before executing tools.
///
/// Example:
/// - A user on Linux may need to launch a Windows tool, but may not have Wine installed.
///   In this case, we can use Steam's `proton` installation for the game.
/// </summary>
public class GameToolRunner
{
    private readonly IProcessRunner _processRunner;
    private readonly AggregateProtontricksDependency? _protontricks;

    /// <summary/>
    public GameToolRunner(IServiceProvider provider)
    {
        _processRunner = provider.GetRequiredService<IProcessRunner>();
        _protontricks = provider.GetService<AggregateProtontricksDependency>();
    }

    /// <summary>
    /// Executes the given command that starts the process.
    /// </summary>
    /// <param name="loadout">The loadout for which to execute the command for.</param>
    /// <param name="command">The command to execute.</param>
    /// <param name="logProcessOutput">Whether to log the process output.</param>
    /// <param name="cancellationToken">Allows you to cancel the task, killing the process prematurely.</param>
    /// <exception cref="CannotStartProgramException">This is Linux, and there is no way to run the program for this game.</exception>
    public async Task<CommandResult> ExecuteAsync(Loadout.ReadOnly loadout, Command command, bool logProcessOutput = true, CancellationToken cancellationToken = default)
    {
        var isLinux = FileSystem.Shared.OS.IsLinux;
        if (!isLinux)
            return await _processRunner.RunAsync(command, logProcessOutput, cancellationToken: cancellationToken);

        // For Linux, if the user is managing the game via Steam, we can use proton (via protontricks)
        var install = loadout.InstallationInstance;
        var programName = Path.GetFileName(command.TargetFilePath);
        if (install.LocatorResult.Store != GameStore.Steam)
            throw new CannotStartProgramException($"{programName} is a Windows program, and on Linux the app can only run those for games installed with Steam.");

        if (_protontricks is null || !await _protontricks.IsAvailable())
            throw new CannotStartProgramException($"Protontricks is needed to run {programName} on Linux, and it isn't installed. Install it (https://github.com/Matoking/protontricks) and try again.");

        var appId = uint.Parse(install.LocatorResult.StoreIdentifier);
        command = await _protontricks.MakeLaunchCommand(command, appId);

        return await _processRunner.RunAsync(command, logProcessOutput, cancellationToken: cancellationToken);
    }
}
