using System.Runtime.CompilerServices;
using System.Xml;
using Bannerlord.ModuleManager;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Extensions;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.Resources;
using static NexusMods.Games.MountAndBlade2Bannerlord.BannerlordConstants;

namespace NexusMods.Games.MountAndBlade2Bannerlord;

public class Helpers
{
    /// <summary>
    /// The modules a launch from this loadout loads: the game's own, and every enabled mod's.
    /// </summary>
    public static async Task<ModuleInfoExtended[]> GetEnabledModulesAsync(
        ILogger logger,
        Loadout.ReadOnly loadout,
        IResourceLoader<Hash, ModuleInfoExtended> pipeline,
        CancellationToken cancellationToken)
    {
        var modModules = await GetEnabledModModulesAsync(logger, loadout, pipeline, cancellationToken).ToArrayAsync(cancellationToken);

        return GetGameModules(logger, loadout.InstallationInstance)
            .Concat(modModules)
            .Where(module => !IsUnusedGameModule(module))
            .DistinctBy(module => module.Id)
            .ToArray();
    }

    /// <summary>
    /// The modules of the loadout's enabled mods, found by path: it doesn't matter which installer put them there.
    /// </summary>
    private static async IAsyncEnumerable<ModuleInfoExtended> GetEnabledModModulesAsync(
        ILogger logger,
        Loadout.ReadOnly loadout,
        IResourceLoader<Hash, ModuleInfoExtended> pipeline,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var moduleInfoFiles = LoadoutItem.FindByLoadout(loadout.Db, loadout)
            .OfTypeLoadoutItemWithTargetPath()
            .OfTypeLoadoutFile()
            .Where(file => IsModuleInfoFile(file.AsLoadoutItemWithTargetPath().TargetPath) && file.AsLoadoutItemWithTargetPath().AsLoadoutItem().IsEnabled());

        foreach (var file in moduleInfoFiles)
        {
            Resource<ModuleInfoExtended> resource;

            try
            {
                resource = await pipeline.LoadResourceAsync(file.Hash, cancellationToken);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Exception while getting manifest `{Path}`", file.AsLoadoutItemWithTargetPath().TargetPath.Item3);
                continue;
            }

            yield return resource.Data;
        }
    }

    /// <summary>
    /// The modules that belong to the installed game, expansions included.
    /// </summary>
    private static IEnumerable<ModuleInfoExtended> GetGameModules(ILogger logger, GameInstallation installation)
    {
        var modulesFolder = installation.Locations.ToAbsolutePath(new GamePath(LocationId.Game, ModsFolder));
        if (!modulesFolder.DirectoryExists()) yield break;

        foreach (var folder in modulesFolder.EnumerateDirectories(recursive: false))
        {
            var file = folder.Combine(SubModuleFile);
            if (!file.FileExists) continue;

            ModuleInfoExtended module;
            try
            {
                using var stream = file.Read();
                var doc = new XmlDocument();
                doc.Load(stream);
                module = ModuleInfoExtended.FromXml(doc);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Exception while getting manifest `{Path}`", file);
                continue;
            }

            // The others belong to mods, which are in the loadout, or were put there outside the app
            if (module.IsOfficial) yield return module;
        }
    }

    /// <summary>
    /// Whether this is an official module that a normal single player launch leaves out.
    /// </summary>
    private static bool IsUnusedGameModule(ModuleInfoExtended module)
    {
        if (!module.IsOfficial) return false;
        // A different way to play that is off until the player picks it in the game's launcher
        if (module.Id == "FastMode") return true;
        return module.IsServerModule || module is { IsMultiplayerModule: true, IsSingleplayerModule: false };
    }

    private static bool IsModuleInfoFile(GamePath path)
    {
        return path.LocationId == LocationId.Game &&
               path.FileName == SubModuleFile &&
               path.Path.Depth == 2 &&
               path.Path.TopParent == ModsFolder;
    }
}
