using System.Collections.Immutable;
using DynamicData.Kernel;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Diagnostics.Emitters;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Library.Installers;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Games.FileHashes.Emitters;
using NexusMods.Games.FOMOD;
using NexusMods.Games.RedEngine.Cyberpunk2077.Emitters;
using NexusMods.Games.RedEngine.Cyberpunk2077.SortOrder;
using NexusMods.Games.RedEngine.ModInstallers;
using NexusMods.Native;
using NexusMods.Native.FileSystems;
using NexusMods.Native.Games;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;

namespace NexusMods.Games.RedEngine.Cyberpunk2077;

[UsedImplicitly]
public class Cyberpunk2077Game : IGame, IGameData<Cyberpunk2077Game>, IHaveSetupFingerprintExcludes, IHaveCollectionLoadOrderFiles, IHaveInstalledGameVersion
{
    /// <summary>
    /// Files the game, REDmod, redscript and Cyber Engine Tweaks write on each machine. They differ between machines
    /// that run the same mods, so the same-setup fingerprint leaves them out.
    /// </summary>
    public IReadOnlyList<string> SetupFingerprintExcludes { get; } =
    [
        "Game/**/*.log",
        "Game/**/*.dmp",
        "Game/r6/logs/**",
        "Game/red4ext/logs/**",
        // REDmod deploy output and the compiled redscript bundle (rebuilt on each machine)
        "Game/r6/cache/modded/**",
        "Game/r6/cache/final.redscripts*",
        // Cyber Engine Tweaks' per-machine state
        "Game/bin/x64/plugins/cyber_engine_tweaks/*.json",
        "Game/bin/x64/plugins/cyber_engine_tweaks/*.ini",
        "Game/bin/x64/plugins/cyber_engine_tweaks/*.sqlite3",
    ];

    public static GameId GameId { get; } = GameId.From("RedEngine.Cyberpunk2077");
    public static string DisplayName => "Cyberpunk 2077";
    public static Optional<Sdk.NexusModsApi.NexusModsGameId> NexusModsGameId => Sdk.NexusModsApi.NexusModsGameId.From(3333);

    public StoreIdentifiers StoreIdentifiers { get; } = new(GameId)
    {
        SteamAppIds = [1091500u],
        GOGProductIds = [2093619782L, 1423049311L],
        EGSCatalogItemId = ["5beededaad9743df90e8f07d92df153f"],
    };

    public IStreamFactory IconImage { get; } = new EmbeddedResourceStreamFactory<Cyberpunk2077Game>("NexusMods.Games.RedEngine.Resources.Cyberpunk2077.thumbnail.webp");
    public IStreamFactory TileImage { get; } = new EmbeddedResourceStreamFactory<Cyberpunk2077Game>("NexusMods.Games.RedEngine.Resources.Cyberpunk2077.tile.webp");

    private readonly Lazy<ILoadoutSynchronizer> _synchronizer;
    public ILoadoutSynchronizer Synchronizer => _synchronizer.Value;
    public ILibraryItemInstaller[] LibraryItemInstallers { get; }
    private readonly Lazy<ISortOrderManager> _sortOrderManager;
    public ISortOrderManager SortOrderManager => _sortOrderManager.Value;
    public IDiagnosticEmitter[] DiagnosticEmitters { get; }

    public Cyberpunk2077Game(IServiceProvider provider)
    {
        _synchronizer = new Lazy<ILoadoutSynchronizer>(() => new Cyberpunk2077Synchronizer(provider));
        _sortOrderManager = new Lazy<ISortOrderManager>(() =>
        {
            var sortOrderManager = provider.GetRequiredService<SortOrderManager>();
            sortOrderManager.RegisterSortOrderVarieties(
                sortOrderVarieties: [
                    provider.GetRequiredService<RedModSortOrderVariety>(),
                ],
                game: this
            );

            return sortOrderManager;
        });

        DiagnosticEmitters =
        [
            new NoWayToSourceFilesOnDisk(),
            new UndeployableLoadoutDueToMissingGameFiles(provider),
            new PatternBasedDependencyEmitter(PatternDefinitions.Definitions, provider),
            new MissingProtontricksForRedModEmitter(provider),
            new MissingRedModEmitter(),
            new WinePrefixRequirementsEmitter(),
        ];

        LibraryItemInstallers =
        [
            FomodXmlInstaller.Create(provider, new GamePath(LocationId.Game, "")),
            new CyberpunkLayoutInstaller(provider),
        ];
    }

    public ImmutableDictionary<LocationId, AbsolutePath> GetLocations(IFileSystem fileSystem, GameLocatorResult gameLocatorResult)
    {
        return new Dictionary<LocationId, AbsolutePath>()
        {
            { LocationId.Game, gameLocatorResult.Path },
            // Skip managing saves for now, to prevent accidental deletion of saves
            // e.g. when removing loadouts, un-managing the game, or uninstalling the app
            // {
            //     LocationId.Saves,
            //     fileSystem.GetKnownPath(KnownPath.HomeDirectory).Combine("Saved Games/CD Projekt Red/Cyberpunk 2077")
            // },
            {
                LocationId.AppData,
                fileSystem.GetKnownPath(KnownPath.LocalApplicationDataDirectory).Combine("CD Projekt Red/Cyberpunk 2077")
            }
        }.ToImmutableDictionary();
    }

    /// <summary>
    /// The id of the archive load order in collections made with Vortex (V2077's <c>ARCHIVE_LOAD_ORDER_ID</c>).
    /// </summary>
    public const string ArchiveLoadOrderId = "cyberpunk2077-archive";

    /// <summary>
    /// Where the game reads the archive load order: listed archives load first, in order, then the rest alphabetically.
    /// </summary>
    public static readonly GamePath ArchiveModListPath = new(LocationId.Game, "archive/pc/mod/modlist.txt");

    /// <summary>
    /// A collection's archive load order becomes <c>archive/pc/mod/modlist.txt</c>, as Vortex writes it. The REDmod
    /// load order (<c>loadOrder</c>) is not read yet.
    /// </summary>
    public IReadOnlyList<(GamePath Path, string Text)> CollectionLoadOrderFiles(IReadOnlyDictionary<string, IReadOnlyList<string>> loadOrders)
    {
        if (!loadOrders.TryGetValue(ArchiveLoadOrderId, out var archives)) return [];
        var modList = NativeCyberpunkLayout.ArchiveModList(archives);
        return modList is null ? [] : [(ArchiveModListPath, modList)];
    }

    public GamePath GetPrimaryFile(GameInstallation installation) => new(LocationId.Game, "bin/x64/Cyberpunk2077.exe");

    public string ReadInstalledGameVersion(GameInstallation installation) =>
        LilypadCore.ReadCyberpunkVersion(RealDisk.PathOf(installation.Locations.ToAbsolutePath(GetPrimaryFile(installation))));

    public bool InstalledGameVersionsMatch(string exported, string installed)
    {
        if (string.Equals(exported, installed, StringComparison.Ordinal)) return true;

        // A single minor digit with no patch is displayed as 2.5, but can also be written 2.50.
        var dot = installed.IndexOf('.');
        return dot >= 0 && dot == installed.Length - 2 && exported == installed + "0";
    }
}
