using CliWrap;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.Generic;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Games.CreationEngine;

public class RunGameViaScriptExtenderTool<TGame> : RunGameTool<TGame> where TGame : IGame
{
    private readonly GamePath _scriptExtenderPath;
    private readonly GameToolRunner _toolRunner;
    
    private RunGameViaScriptExtenderTool(IServiceProvider serviceProvider, TGame game, GamePath scriptExtenderPath) : base(serviceProvider, game)
    {
        _scriptExtenderPath = scriptExtenderPath;
        _toolRunner = serviceProvider.GetRequiredService<GameToolRunner>();
    }

    public static IRunGameTool Create(IServiceProvider serviceProvider, GamePath scriptExtenderPath)
    {
        return new RunGameViaScriptExtenderTool<TGame>(serviceProvider, serviceProvider.GetRequiredService<TGame>(), scriptExtenderPath);
    }

    protected override ValueTask<AbsolutePath> GetGamePath(Loadout.ReadOnly loadout)
    {
        var installationInstance = loadout.InstallationInstance;
        var extenderPath = installationInstance.Locations.ToAbsolutePath(_scriptExtenderPath);
        if (extenderPath.FileExists) return ValueTask.FromResult(extenderPath);
        return base.GetGamePath(loadout);
    }

    /// <summary>
    /// Steam starts the game itself, not the script extender's loader, so the loader is run in the game's Proton prefix.
    /// </summary>
    protected override async Task RunWindowsProgramOnLinux(Loadout.ReadOnly loadout, AbsolutePath program, string[] commandLineArgs, CancellationToken cancellationToken)
    {
        var command = Cli.Wrap(program.ToString())
            .WithArguments(commandLineArgs)
            .WithWorkingDirectory(program.Parent.ToString());

        await _toolRunner.ExecuteAsync(loadout, command, cancellationToken: cancellationToken);
    }
}
