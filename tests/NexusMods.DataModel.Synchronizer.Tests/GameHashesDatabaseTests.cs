using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.Games.FileHashes.Models;
using NexusMods.Abstractions.GuidedInstallers;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Backend;
using NexusMods.Games.FileHashes;
using NexusMods.Games.FOMOD;
using NexusMods.Games.RedEngine;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.HyperDuck;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.NexusModsApi;
using NexusMods.Sdk.Settings;
using NexusMods.StandardGameLocators.TestHelpers;
using NSubstitute;
using Xunit.Abstractions;
using Xunit.DependencyInjection;
using OperatingSystem = NexusMods.Abstractions.Games.FileHashes.Values.OperatingSystem;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// The real game hashes database: the one that comes with the app, and updates of it.
/// </summary>
public sealed class GameHashesDatabaseTests : IDisposable
{
    private readonly FakeServer _server = new();
    private readonly IHost _host;
    private readonly IFileHashesService _service;
    private readonly IConnection _connection;

    public GameHashesDatabaseTests(ITestOutputHelper helper)
    {
        _host = new HostBuilder().ConfigureServices(services => services
            .AddSingleton<IGuidedInstaller, NullGuidedInstaller>()
            .AddDefaultServicesForTesting(stubbedFileHashService: false)
            .AddFomod()
            .AddGames()
            .AddGameServices()
            .AddLoadoutAbstractions()
            .AddUniversalGameLocator<Cyberpunk2077Game>(new Version("1.61"))
            .AddRedEngineGames()
            .AddSingleton(new HttpClient(_server))
            .AddSingleton<ITestOutputHelperAccessor>(new Accessor { Output = helper })
        ).Build();
        _service = _host.Services.GetRequiredService<IFileHashesService>();
        _connection = _host.Services.GetRequiredService<IConnection>();
    }

    private sealed class Accessor : ITestOutputHelperAccessor
    {
        public ITestOutputHelper? Output { get; set; }
    }

    public void Dispose()
    {
        var folder = _host.Services.GetRequiredService<ISettingsManager>().Get<FileHashesServiceSettings>()
            .HashDatabaseLocation.ToPath(_host.Services.GetRequiredService<IFileSystem>());
        _host.Dispose();
        folder.DeleteDirectory(recursive: true);
        _server.Dispose();
    }

    /// <summary>
    /// Serves the database that comes with the app as an update from today.
    /// </summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        public bool IsOnline { get; set; }
        public int ManifestRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isManifest = request.RequestUri!.AbsolutePath.EndsWith("manifest.json", StringComparison.Ordinal);
            if (isManifest) ManifestRequests++;
            if (!IsOnline) throw new HttpRequestException("offline");

            var resources = typeof(FileHashesServiceSettings).Assembly;
            HttpContent content = isManifest
                ? new StringContent($$"""{"created_at":"{{DateTimeOffset.UtcNow:O}}","assets":[]}""")
                : new StreamContent(resources.GetManifestResourceStream(resources.GetManifestResourceNames().Single(name => name.EndsWith("games_hashes_db.zip", StringComparison.Ordinal)))!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private int OpenHashDatabases() => _connection
        .Query<string>($"SELECT Name FROM mnemonicdb_active_connections()")
        .Count(static name => name == "hashes");

    [Fact]
    public async Task UpdateReplacesTheDatabaseForQueries()
    {
        var old = await _service.GetFileHashesDb();
        OpenHashDatabases().Should().Be(1);

        _server.IsOnline = true;
        await _service.CheckForUpdate(forceUpdate: true);

        _service.Current.Should().NotBeSameAs(old);
        OpenHashDatabases().Should().Be(1, "queries find the database by its name");
        _connection.Query<long>($"SELECT count(*) FROM MDB_STEAMMANIFEST(DbName=>'hashes')").Single().Should().Be(SteamManifest.All(_service.Current).Count);

        // Something can still be reading from the old one
        SteamManifest.All(old).Count.Should().BePositive();
    }

    [Fact]
    public async Task FailedUpdateCheckIsRepeated()
    {
        await _service.GetFileHashesDb();
        await _service.CheckForUpdate();
        _server.ManifestRequests.Should().Be(2, "the first check failed");

        _server.IsOnline = true;
        await _service.CheckForUpdate();
        await _service.CheckForUpdate();
        _server.ManifestRequests.Should().Be(3, "a check that worked is only repeated after a while");
    }

    [Fact]
    public async Task EpicLoadoutsGetTheOriginalFilesOfTheirVersion()
    {
        var db = await _service.GetFileHashesDb();
        var build = EpicGameStoreBuild.All(db).First(static build => build.Files.Count > 0);
        var locatorIds = new[] { LocatorId.From(build.ManifestHash.Value) };
        _service.IsKnownVersion((GameStore.EGS, locatorIds)).Should().BeTrue();

        using var tx = _connection.BeginTransaction();
        var installation = new GameInstallMetadata.New(tx)
        {
            Name = "Game",
            GameId = Cyberpunk2077Game.NexusModsGameId.Value,
            Path = "/game",
            Store = GameStore.EGS,
        };
        var loadout = new Loadout.New(tx)
        {
            Name = "Loadout",
            ShortName = "A",
            InstallationId = installation,
            LoadoutKind = LoadoutKind.Default,
            Revision = 0,
            GameVersion = VanityVersion.From("1.0"),
            LocatorIds = locatorIds,
        };
        await tx.Commit();

        var files = _connection.Query<(RelativePath, Hash)>($"SELECT Path, Hash FROM file_hashes.loadout_files({_connection})").ToHashSet();
        files.Should().NotBeEmpty();
        files.Should().BeEquivalentTo(_service.GetGameFiles((GameStore.EGS, locatorIds)).Select(static file => (file.Path.Path, file.Hash)).ToHashSet());
    }

    [Fact]
    public async Task VersionNameIsLookedUpForTheSystemOfTheInstallation()
    {
        var db = await _service.GetFileHashesDb();

        // A version name that this game has on several systems
        var definitions = VersionDefinition.All(db)
            .Where(static definition => definition.SteamManifests.Count > 0)
            .GroupBy(static definition => (definition.GameId, definition.Name))
            .First(static group => group.Select(static definition => definition.OperatingSystem).Distinct().Count() == group.Count() && group.Count() > 1)
            .ToArray();

        foreach (var definition in definitions)
        {
            var ids = _service.GetLocatorIdsForVanityVersion(Installation(definition), VanityVersion.From(definition.Name));
            ids.Should().ContainSingle().Which.Should().BeEquivalentTo(_service.GetLocatorIdsForVersionDefinition(GameStore.Steam, definition));
        }

        _service.GetLocatorIdsForVanityVersion(Installation(definitions[0]), VanityVersion.From("no such version")).Should().BeEmpty();
    }

    private static GameInstallation Installation(VersionDefinition.ReadOnly definition)
    {
        var game = Substitute.For<IGameData>();
        game.NexusModsGameId.Returns(definition.GameId);

        return new GameInstallation(new GameLocatorResult
        {
            Game = game,
            Path = default,
            Store = GameStore.Steam,
            StoreIdentifier = "",
            LocatorIds = [],
            Locator = Substitute.For<IGameLocator>(),
            Platform = definition.OperatingSystem switch
            {
                OperatingSystem.Windows => System.Runtime.InteropServices.OSPlatform.Windows,
                OperatingSystem.Linux => System.Runtime.InteropServices.OSPlatform.Linux,
                _ => System.Runtime.InteropServices.OSPlatform.OSX,
            },
        }, default(GameLocations));
    }
}
