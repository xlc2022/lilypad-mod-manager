using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Abstractions.Steam;
using NexusMods.Abstractions.Steam.DTOs;
using NexusMods.Abstractions.Steam.Values;
using NexusMods.Backend;
using NexusMods.CrossPlatform;
using NexusMods.Games.Generic;
using NexusMods.Games.RedEngine;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Hashes;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// Steam game whose version the file hash database doesn't know, checked against Steam's file list.
/// </summary>
public class StoreGameFileVerifierTests : AIsolatedGameTest<StoreGameFileVerifierTests, Cyberpunk2077Game>
{
    private static readonly GamePath Exe = new(LocationId.Game, "bin/x64/Cyberpunk2077.exe");
    private static readonly GamePath Archive = new(LocationId.Game, "archive/pc/content/basegame_1_engine.archive");
    private static readonly GamePath Ini = new(LocationId.Game, "engine/config/base/engine.ini");
    private static readonly GamePath NewArchive = new(LocationId.Game, "archive/pc/content/basegame_5_new.archive");
    private static readonly GamePath ModFile = new(LocationId.Game, "bin/x64/plugins/mod.dll");

    private const uint SteamAppId = 1091500;
    private const uint GameDepot = 1091501;
    private const uint DlcDepot = 2138330;
    private const uint DlcAppId = 2138330;
    private const ulong DlcManifest = 5565496786254603194;

    private readonly UniversalStubbedGameLocator<Cyberpunk2077Game> _locator;
    private readonly FakeSteamSession _steam;
    private readonly FakeSteamAccount _auth;

    public StoreGameFileVerifierTests(ITestOutputHelper helper) : base(helper)
    {
        _locator = ServiceProvider.GetServices<IGameLocator>().OfType<UniversalStubbedGameLocator<Cyberpunk2077Game>>().Single();
        _locator.LocatorIds = [StubbedFileHasherService.UnknownVersionLocatorId];
        _locator.StoreIdentifier = SteamAppId.ToString();
        _steam = (FakeSteamSession)ServiceProvider.GetRequiredService<ISteamSession>();
        _auth = (FakeSteamAccount)ServiceProvider.GetRequiredService<ISteamAccount>();
    }

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddOSInterop()
            .AddRuntimeDependencies()
            .AddGenericGameSupport()
            .AddUniversalGameLocator<Cyberpunk2077Game>(new Version("1.61"), stores: [GameStore.Steam], gameFolder: "steamapps/common/Cyberpunk 2077")
            .AddRedEngineGames()
            .AddSingleton<ISteamSession, FakeSteamSession>()
            .AddSingleton<ISteamAccount, FakeSteamAccount>();
    }

    private IStoreGameFileVerifier Verifier => ServiceProvider.GetServices<IStoreGameFileVerifier>().Single(v => v.Supports(GameInstallation));

    /// <summary>
    /// Writes Steam's app manifest of the game, as Steam does after installing or patching it.
    /// </summary>
    private async Task WriteAppManifest(string? betaKey, params (uint Depot, ulong Manifest)[] depots)
    {
        var installedDepots = string.Join("\n", depots.Select(d =>
        {
            var dlc = d.Depot == DlcDepot ? $"\t\t\t\"dlcappid\"\t\t\"{DlcAppId}\"\n" : "";
            return $"\t\t\"{d.Depot}\"\n\t\t{{\n\t\t\t\"manifest\"\t\t\"{d.Manifest}\"\n\t\t\t\"size\"\t\t\"1\"\n{dlc}\t\t}}";
        }));
        var mountedConfig = betaKey is null ? "" : $"\t\"MountedConfig\"\n\t{{\n\t\t\"BetaKey\"\t\t\"{betaKey}\"\n\t}}\n";
        var text = $"\"AppState\"\n{{\n\t\"appid\"\t\t\"{SteamAppId}\"\n\t\"name\"\t\t\"Cyberpunk 2077\"\n\t\"installdir\"\t\t\"Cyberpunk 2077\"\n\t\"InstalledDepots\"\n\t{{\n{installedDepots}\n\t}}\n{mountedConfig}}}\n";
        await _locator.Root.Combine("steamapps").Combine($"appmanifest_{SteamAppId}.acf").WriteAllTextAsync(text);
    }

    private static ulong ManifestOf(LocatorId id) => ulong.Parse(id.Value);

    private async Task Write(GamePath path, string content)
    {
        var fullPath = GameInstallation.Locations.ToAbsolutePath(path);
        fullPath.Parent.CreateDirectory();
        await fullPath.WriteAllTextAsync(content);
    }

    private static Manifest.FileData StoreFile(GamePath path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return new Manifest.FileData
        {
            Path = path.Path,
            Size = Size.From((ulong)bytes.Length),
            Hash = Sha1Hasher.Hash(bytes),
            Chunks = [],
        };
    }

    private static Manifest.FileData Directory(string path) => new()
    {
        Path = path,
        Size = Size.Zero,
        Hash = default(Sha1Value),
        Chunks = [],
    };

    private GamePath[] ExternalChanges(Loadout.ReadOnly loadout)
    {
        loadout = loadout.Rebase();
        return LoadoutOverridesGroup.FindByOverridesFor(loadout.Db, loadout.Id)
            .SelectMany(overrides => overrides.AsLoadoutItemGroup().Children)
            .OfTypeLoadoutItemWithTargetPath()
            .Select(item => (GamePath)item.TargetPath)
            .ToArray();
    }

    private async Task<Loadout.ReadOnly> AddGameCheckedWithSteam()
    {
        await Write(Exe, "exe v1");
        await Write(Archive, "archive v1");
        await Write(Ini, "ini v1");
        await Write(ModFile, "a mod the user copied in");

        await WriteAppManifest(null, (GameDepot, ManifestOf(StubbedFileHasherService.UnknownVersionLocatorId)));
        _steam.Manifests[(GameDepot, ManifestOf(StubbedFileHasherService.UnknownVersionLocatorId))] =
        [
            Directory("bin"),
            StoreFile(Exe, "exe v1"),
            StoreFile(Archive, "archive v1"),
            StoreFile(Ini, "ini v1"),
        ];

        GameInstallation.LocatorResult.Store.Should().Be(GameStore.Steam);
        GameInstallation.LocatorResult.StoreIdentifier.Should().Be(SteamAppId.ToString());
        ServiceProvider.GetService<ISteamSession>().Should().NotBeNull();
        Verifier.Supports(GameInstallation).Should().BeTrue();
        var result = await Verifier.VerifyAndRecord(GameInstallation);
        result.Should().Be(new StoreGameFileVerification(StoreFiles: 3, MatchingFiles: 3, DifferentFiles: 0));

        return await CreateLoadout();
    }

    [Fact]
    public async Task FilesSteamListsAreGameFiles()
    {
        var loadout = await AddGameCheckedWithSteam();

        ExternalChanges(loadout).Should().BeEquivalentTo([ModFile], "only the file Steam doesn't list is an external change");

        var syncTree = await Synchronizer.BuildSyncTree(loadout.Rebase());
        syncTree[Exe].SourceItemType.Should().Be(LoadoutSourceItemType.Game);
        syncTree[Ini].SourceItemType.Should().Be(LoadoutSourceItemType.Game);
    }

    [Fact]
    public async Task SteamUpdateOfManagedGameIsRecognised()
    {
        var loadout = await AddGameCheckedWithSteam();

        // Steam patches the game: changes a file, adds one and removes one
        await Write(Ini, "ini v2 from the patch");
        await Write(NewArchive, "archive added by the patch");
        GameInstallation.Locations.ToAbsolutePath(Archive).Delete();
        _locator.LocatorIds = [StubbedFileHasherService.UnknownUpdatedVersionLocatorId];
        await WriteAppManifest(null, (GameDepot, ManifestOf(StubbedFileHasherService.UnknownUpdatedVersionLocatorId)));
        _steam.Manifests[(GameDepot, ManifestOf(StubbedFileHasherService.UnknownUpdatedVersionLocatorId))] =
        [
            StoreFile(Exe, "exe v1"),
            StoreFile(Ini, "ini v2 from the patch"),
            StoreFile(NewArchive, "archive added by the patch"),
        ];

        loadout = await Synchronizer.Synchronize(loadout);

        ExternalChanges(loadout).Should().BeEquivalentTo([ModFile], "the patched files are game files, not external changes");

        var syncTree = await Synchronizer.BuildSyncTree(loadout.Rebase());
        syncTree[Ini].SourceItemType.Should().Be(LoadoutSourceItemType.Game);
        syncTree[NewArchive].SourceItemType.Should().Be(LoadoutSourceItemType.Game);
        syncTree.Should().NotContainKey(Archive, "Steam removed it");
        (await GameInstallation.Locations.ToAbsolutePath(Ini).ReadAllTextAsync()).Should().Be("ini v2 from the patch");
        GameInstallation.Locations.ToAbsolutePath(NewArchive).FileExists.Should().BeTrue();
        _steam.ConnectCalls.Should().Be(2, "a signed-in user's update is checked automatically");
    }

    [Fact]
    public async Task UpdateWithoutSignInKeepsPatchedFiles()
    {
        var loadout = await AddGameCheckedWithSteam();
        _auth.SignedIn = false;

        await Write(Ini, "ini v2 from the patch");
        _locator.LocatorIds = [StubbedFileHasherService.UnknownUpdatedVersionLocatorId];

        loadout = await Synchronizer.Synchronize(loadout);

        _steam.ConnectCalls.Should().Be(1, "only the first check, which the user started, signs in");
        (await GameInstallation.Locations.ToAbsolutePath(Ini).ReadAllTextAsync()).Should().Be("ini v2 from the patch", "the patched file stays");
        ExternalChanges(loadout).Should().BeEquivalentTo([ModFile], "a recorded game file that changed during the update is taken as the update's");

        var syncTree = await Synchronizer.BuildSyncTree(loadout.Rebase());
        syncTree[Ini].SourceItemType.Should().Be(LoadoutSourceItemType.Game);
        syncTree[Ini].Loadout.Hash.Should().Be(syncTree[Ini].Disk.Hash);
    }

    [Fact]
    public async Task StoppingManagementDeletesOnlyFilesSteamDoesNotList()
    {
        await AddGameCheckedWithSteam();

        await LoadoutManager.UnManage(GameInstallation, runGc: false, cleanGameFolder: true);

        foreach (var gamePath in new[] { Exe, Archive, Ini })
            GameInstallation.Locations.ToAbsolutePath(gamePath).FileExists.Should().BeTrue($"Steam lists {gamePath}");

        GameInstallation.Locations.ToAbsolutePath(ModFile).FileExists.Should().BeFalse("Steam confirmed it isn't a game file");
    }

    [Fact]
    public async Task EachManifestIsAskedForOnceFromItsOwnDepot()
    {
        // The game and a DLC, each in its own depot, installed from a beta branch. Steam serves the DLC's depot under
        // the DLC's app id.
        await Write(Exe, "exe v1");
        await Write(Ini, "dlc ini");
        var gameManifest = ManifestOf(StubbedFileHasherService.UnknownVersionLocatorId);
        LocatorId[] installed = [StubbedFileHasherService.UnknownVersionLocatorId, LocatorId.From(DlcManifest.ToString())];
        await WriteAppManifest("beta", (GameDepot, gameManifest), (DlcDepot, DlcManifest));
        _steam.Manifests[(GameDepot, gameManifest)] = [StoreFile(Exe, "exe v1")];
        _steam.Manifests[(DlcDepot, DlcManifest)] = [StoreFile(Ini, "dlc ini")];

        var result = await Verifier.VerifyAndRecord(GameInstallation, installed);

        result.Should().Be(new StoreGameFileVerification(StoreFiles: 2, MatchingFiles: 2, DifferentFiles: 0));
        _steam.Requests.Should().Equal(
            (SteamAppId, GameDepot, gameManifest, "beta"),
            (DlcAppId, DlcDepot, DlcManifest, "beta"));
    }

    [Fact]
    public async Task ManifestSteamDoesNotListFailsWithoutAskingSteam()
    {
        await Write(Exe, "exe v1");
        // Steam is half-way through an update: its app manifest already names another manifest
        await WriteAppManifest(null, (GameDepot, ManifestOf(StubbedFileHasherService.UnknownUpdatedVersionLocatorId)));

        var act = () => Verifier.VerifyAndRecord(GameInstallation);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*doesn't list depot manifest 900000001*");
        _steam.Requests.Should().BeEmpty("the depot of a manifest is never guessed");
    }

    [Fact]
    public async Task MissingAppManifestIsReported()
    {
        await Write(Exe, "exe v1");

        var act = () => Verifier.VerifyAndRecord(GameInstallation);

        await act.Should().ThrowAsync<NexusMods.Native.NativeCallException>();
        _steam.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task FileInAFolderWithOtherCapitalsIsRead()
    {
        await Write(new GamePath(LocationId.Game, "Engine/Config/base/engine.ini"), "ini v1");
        var manifest = ManifestOf(StubbedFileHasherService.UnknownVersionLocatorId);
        await WriteAppManifest(null, (GameDepot, manifest));
        _steam.Manifests[(GameDepot, manifest)] = [StoreFile(Ini, "ini v1")];

        var result = await Verifier.VerifyAndRecord(GameInstallation);

        result.Should().Be(new StoreGameFileVerification(StoreFiles: 1, MatchingFiles: 1, DifferentFiles: 0));
    }

    private class FakeSteamAccount : ISteamAccount
    {
        private readonly R3.ReactiveProperty<SteamAccountState> _state = new(new SteamAccountState(true, "someone", 1, null, false));

        public bool SignedIn
        {
            get => _state.Value.IsSignedIn;
            set => _state.Value = value ? new SteamAccountState(true, "someone", 1, null, false) : SteamAccountState.SignedOut;
        }

        public SteamAccountState Current => _state.Value;
        public R3.Observable<SteamAccountState> State => _state;
        public Task<SteamAccountState> SignInAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("Would show a QR code");
        public Task SignOutAsync()
        {
            SignedIn = false;
            return Task.CompletedTask;
        }
    }

    private class FakeSteamSession(ISteamAccount account) : ISteamSession
    {
        public Dictionary<(uint Depot, ulong Manifest), Manifest.FileData[]> Manifests { get; } = new();
        public List<(uint App, uint Depot, ulong Manifest, string Branch)> Requests { get; } = [];
        public int ConnectCalls { get; private set; }

        public async Task Connect(CancellationToken token)
        {
            await Task.Yield();
            if (!account.Current.IsSignedIn) throw new InvalidOperationException("Would show a QR code");
            ConnectCalls++;
        }

        public Task<ProductInfo> GetProductInfoAsync(AppId appId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The depots of installed manifests come from Steam's app manifest");

        public Task<Manifest> GetManifestContents(AppId appId, DepotId depotId, ManifestId manifestId, string branch, CancellationToken token = default)
        {
            Requests.Add((appId.Value, depotId.Value, manifestId.Value, branch));
            return Task.FromResult(new Manifest
            {
                ManifestId = manifestId,
                DepotId = depotId,
                CreationTime = DateTimeOffset.UnixEpoch,
                TotalCompressedSize = Size.Zero,
                TotalUncompressedSize = Size.Zero,
                Files = Manifests[(depotId.Value, manifestId.Value)],
            });
        }

        public Stream GetFileStream(AppId appId, Manifest manifest, RelativePath file) => throw new NotSupportedException();
    }
}
