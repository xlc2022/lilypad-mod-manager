using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.Loadouts;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Games.FOMOD;

/// <summary>
/// The files a FOMOD script can ask for.
/// </summary>
/// <param name="Active">The game's own files and the files of enabled mods.</param>
/// <param name="Present">The active files and the files of disabled mods.</param>
public sealed record InstalledFiles(IReadOnlySet<GamePath> Active, IReadOnlySet<GamePath> Present)
{
    public static readonly InstalledFiles None = new(new HashSet<GamePath>(), new HashSet<GamePath>());

    /// <summary>
    /// Gathers the files of the loadout.
    /// </summary>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="loadout">The loadout.</param>
    /// <param name="targetGroup">
    /// The group the mod is installed into. It counts as enabled: a collection stays disabled until all of its mods are
    /// installed.
    /// </param>
    public static async ValueTask<InstalledFiles> Load(IServiceProvider serviceProvider, Loadout.ReadOnly loadout, EntityId? targetGroup)
    {
        var fileHashes = serviceProvider.GetRequiredService<IFileHashesService>();
        await fileHashes.GetFileHashesDb();

        var db = loadout.Db;
        var active = new HashSet<GamePath>();
        foreach (var file in fileHashes.GetGameFiles((loadout.Installation.Store, loadout.LocatorIds.ToArray())))
            active.Add(file.Path);
        foreach (var file in LocalGameFile.FindByGame(db, loadout.InstallationId))
            active.Add(file.Path);

        // The target group and its parents
        var enabledGroups = new HashSet<EntityId>();
        for (var current = targetGroup; current.HasValue;)
        {
            enabledGroups.Add(current.Value);
            current = LoadoutItem.Parent.TryGetValue(LoadoutItem.Load(db, current.Value), out var parent) ? parent : null;
        }

        var disabled = new HashSet<GamePath>();
        var deleted = new List<GamePath>();
        var groupStates = new Dictionary<EntityId, bool>();

        foreach (var item in LoadoutItem.FindByLoadout(db, loadout).OfTypeLoadoutItemWithTargetPath())
        {
            GamePath path = item.TargetPath;
            var isEnabled = IsEnabled(item.AsLoadoutItem());

            if (item.TryGetAsDeletedFile(out _))
            {
                if (isEnabled) deleted.Add(path);
            }
            else
            {
                (isEnabled ? active : disabled).Add(path);
            }
        }

        // Only the overrides hold deleted files, and they win over every mod
        active.ExceptWith(deleted);

        var present = new HashSet<GamePath>(active);
        present.UnionWith(disabled);
        return new InstalledFiles(active, present);

        bool IsEnabled(LoadoutItem.ReadOnly item)
        {
            if (item.IsDisabled && !enabledGroups.Contains(item.Id)) return false;
            if (!LoadoutItem.Parent.TryGetValue(item, out var parent)) return true;

            if (groupStates.TryGetValue(parent, out var isEnabled)) return isEnabled;
            isEnabled = IsEnabled(LoadoutItem.Load(db, parent));
            groupStates[parent] = isEnabled;
            return isEnabled;
        }
    }
}
