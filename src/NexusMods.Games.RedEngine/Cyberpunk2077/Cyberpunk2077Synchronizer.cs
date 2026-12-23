using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Sdk.Settings;
using NexusMods.Games.RedEngine.Cyberpunk2077.Emitters;
using NexusMods.Sdk.Games;
using NexusMods.Paths;
using NexusMods.Sdk.Loadouts;
using R3;

namespace NexusMods.Games.RedEngine.Cyberpunk2077;

public class Cyberpunk2077Synchronizer : ALoadoutSynchronizer
{
    private Cyberpunk2077Settings _settings;
    
    /// <summary>
    /// Redmod deploys combined mods to the redmod cache folder
    /// </summary>
    private static GamePath RedModCacheFolder => new(LocationId.Game, "r6/cache/modded");
    
    /// <summary>
    /// Redmod stages the scripts in the redmod/scripts folder
    /// </summary>
    private static GamePath RedModScriptsFolder => new(LocationId.Game, "tools/redmod/scripts");
    
    /// <summary>
    /// Redmod stages the tweaks in the redmod/tweaks folder
    /// </summary>
    private static GamePath RedModTweaksFolder => new(LocationId.Game, "tools/redmod/tweaks");
    
    private static GamePath ArchivePcContentFolder => new(LocationId.Game, "archive/pc/content");
    
    private static GamePath ArchivePcEp1Folder => new(LocationId.Game, "archive/pc/ep1");
    
    
    private readonly RedModDeployTool _redModTool;
    
    protected internal Cyberpunk2077Synchronizer(IServiceProvider provider) : base(provider)
    {
        var settingsManager = provider.GetRequiredService<ISettingsManager>();

        _settings = settingsManager.Get<Cyberpunk2077Settings>();
        settingsManager.GetChanges<Cyberpunk2077Settings>(prependCurrent: false).Subscribe(value => _settings = value);
        _redModTool = provider.GetServices<ITool>().OfType<RedModDeployTool>().First();
    }

    private static readonly GamePath[] IgnoredBackupFolders =
    [
        ArchivePcContentFolder,
        ArchivePcEp1Folder,
    ];

    /// <summary>
    /// Folders whose files the game and its frameworks write while running: REDmod's deploy output and redscript's
    /// compiled scripts (<c>r6/cache/modded</c>) and log folders.
    /// </summary>
    private static readonly GamePath[] RuntimeFolders =
    [
        RedModCacheFolder,
        new(LocationId.Game, "r6/logs"),
        new(LocationId.Game, "red4ext/logs"),
    ];

    /// <summary>
    /// The copy of the game's compiled scripts that older redscript versions keep before replacing them.
    /// </summary>
    private static readonly GamePath RedscriptBackup = new(LocationId.Game, "r6/cache/final.redscripts.bk");

    private static readonly Extension[] RuntimeExtensions = [new(".log"), new(".dmp")];

    /// <summary>
    /// Whether the game or a framework writes this file while running: logs, crash dumps, REDmod's deploy output and
    /// redscript's compiled scripts. They are rebuilt on every launch and differ between machines, so they are not
    /// indexed: they never show up as External Changes and don't go into loadouts or setup files, where a stale copy
    /// could come back after a game patch or on another machine.
    /// </summary>
    public static bool IsRuntimeFile(GamePath path)
    {
        if (path.LocationId != LocationId.Game) return false;
        if (RuntimeExtensions.Contains(path.Extension)) return true;
        if (path == RedscriptBackup) return true;
        return RuntimeFolders.Any(folder => path.Path.InFolder(folder.Path));
    }

    /// <inheritdoc />
    protected override IGamePathFilter GamePathFilter { get; } = GamePathFilters.Create(IsRuntimeFile);

    public override async Task<Loadout.ReadOnly> Synchronize(Loadout.ReadOnly loadout, SynchronizeLoadoutJob? job)
    {
        loadout = await base.Synchronize(loadout, job);
        if (!MissingRedModEmitter.HasRedMods(loadout, out _, out var numRedModDirs))
        {
            DeleteRedModDeployOutput(loadout);
            return loadout;
        }

        if (!MissingRedModEmitter.HasRedModToolInstalled(loadout, out _))
        {
            Logger.LogWarning("RedMod tool isn't installed but the loadout contains `{Count}` red mods", numRedModDirs);
            return loadout;
        }

        await _redModTool.Execute(loadout, CancellationToken.None);
        return await base.Synchronize(loadout, job);
    }

    /// <summary>
    /// The game loads whatever REDmod deployed last, so without this it would keep running REDmods that are gone.
    /// redscript's compiled scripts are in the same folder; it writes them again on every launch.
    /// </summary>
    private static void DeleteRedModDeployOutput(Loadout.ReadOnly loadout)
    {
        var folder = loadout.InstallationInstance.Locations.ToAbsolutePath(RedModCacheFolder);
        if (!folder.DirectoryExists()) return;

        foreach (var file in folder.EnumerateFiles().ToArray())
            file.Delete();
    }

    public override bool IsIgnoredBackupPath(GamePath path)
    {
        if (_settings.DoFullGameBackup)
            return false;
        
        if (path.LocationId != LocationId.Game)
            return false;
        
        return IgnoredBackupFolders.Any(ignore => path.Path.InFolder(ignore.Path));
    }

}
