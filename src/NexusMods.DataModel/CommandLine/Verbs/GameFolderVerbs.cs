using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Cli;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.DataModel.CommandLine.Verbs;

/// <summary>
/// CLI verbs for games added from a folder (<see cref="IGameFolderService"/>).
/// </summary>
public static class GameFolderVerbs
{
    public static IServiceCollection AddGameFolderVerbs(this IServiceCollection services) =>
        services
            .AddModule("game", "Commands for games added from a folder")
            .AddVerb(() => CheckFolder)
            .AddVerb(() => AddFolder)
            .AddVerb(() => ListFolders)
            .AddVerb(() => ForgetFolder);

    [Verb("game check-folder", "Shows which supported games a folder holds, without adding anything")]
    private static async Task<int> CheckFolder(
        [Injected] IRenderer renderer,
        [Option("f", "folder", "Folder to check")] AbsolutePath folder,
        [Injected] IGameFolderService service)
    {
        var check = service.Check(folder);
        if (!check.Exists)
        {
            await renderer.Error("{0} is not a folder.", folder);
            return 1;
        }

        if (check.Candidates.Count == 0)
        {
            await renderer.TextLine("No supported game found in {0}, the folders above it or the folders directly inside it.", folder);
            return 1;
        }

        await renderer.Table(["Game", "Folder", "Installed by", "Status"],
            check.Candidates.Select(c => new object[] { c.Game.DisplayName, c.Path.ToString(), DescribeStore(c.Store), DescribeStatus(c) }));
        return 0;
    }

    [Verb("game add-folder", "Adds the game in a folder that the app didn't find by itself")]
    private static async Task<int> AddFolder(
        [Injected] IRenderer renderer,
        [Option("f", "folder", "The game's folder, or a folder inside or directly above it")] AbsolutePath folder,
        [Injected] IGameFolderService service,
        [Injected] CancellationToken token)
    {
        var check = service.Check(folder);
        if (!check.Exists)
        {
            await renderer.Error("{0} is not a folder.", folder);
            return 1;
        }

        if (check.Candidates.Count == 0)
        {
            await renderer.Error("No supported game found in {0}, the folders above it or the folders directly inside it.", folder);
            return 1;
        }

        var failed = false;
        foreach (var candidate in check.Candidates)
        {
            if (candidate.Existing is not null)
            {
                await renderer.TextLine("{0} in {1} is already in your games.", candidate.Game.DisplayName, candidate.Path);
                continue;
            }

            try
            {
                var installation = await service.Add(candidate, token);
                await renderer.TextLine("Added {0} from {1} (installed by: {2}).", installation.Game.DisplayName, installation.LocatorResult.Path, DescribeStore(installation.LocatorResult.Store));
            }
            catch (GameFolderException e)
            {
                await renderer.Error("{0}", e.Message);
                failed = true;
            }
        }

        return failed ? 1 : 0;
    }

    [Verb("game folders", "Lists the game folders that were added by hand")]
    private static async Task<int> ListFolders(
        [Injected] IRenderer renderer,
        [Injected] IGameFolderService service)
    {
        var folders = service.GetAddedFolders();
        if (folders.Count == 0)
        {
            await renderer.TextLine("No game folders were added by hand.");
            return 0;
        }

        await renderer.Table(["Game", "Folder", "Installed by", "Status"],
            folders.Select(f => new object[]
            {
                f.Game?.DisplayName ?? "(no longer supported)",
                f.Path.ToString(),
                f.Installation is null ? "-" : DescribeStore(f.Installation.LocatorResult.Store),
                f.Installation is not null ? "in use" : f.Path.DirectoryExists() ? "hidden by another copy of the game" : "folder not found",
            }));
        return 0;
    }

    [Verb("game forget-folder", "Forgets a game folder that was added by hand. Nothing on disk is touched")]
    private static async Task<int> ForgetFolder(
        [Injected] IRenderer renderer,
        [Option("f", "folder", "The folder to forget, as shown by 'game folders'")] AbsolutePath folder,
        [Injected] IGameFolderService service,
        [Injected] CancellationToken token)
    {
        try
        {
            if (await service.Forget(folder, token))
            {
                await renderer.TextLine("Forgot {0}.", folder);
                return 0;
            }

            await renderer.Error("{0} is not a folder that was added by hand. Run 'game folders' to see them.", folder);
            return 1;
        }
        catch (GameFolderException e)
        {
            await renderer.Error("{0}", e.Message);
            return 1;
        }
    }

    private static string DescribeStore(GameStore store) => store == GameStore.ManuallyAdded ? "unknown" : store.Value;

    private static string DescribeStatus(GameFolderCandidate candidate)
    {
        if (candidate.Existing is not null) return "already in your games";
        if (candidate.Conflict is not null) return $"can't be added: the app already has this game from the same store in {candidate.Conflict.LocatorResult.Path}";
        return "can be added";
    }
}
