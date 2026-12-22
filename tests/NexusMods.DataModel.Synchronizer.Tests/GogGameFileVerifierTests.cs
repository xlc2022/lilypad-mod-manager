using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Backend;
using NexusMods.CrossPlatform;
using NexusMods.DataModel.GameFiles;
using NexusMods.Games.Generic;
using NexusMods.Games.RedEngine;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Native.Gog;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// GOG game whose version the file hash database doesn't know, checked against GOG's file list.
/// </summary>
public class GogGameFileVerifierTests : AIsolatedGameTest<GogGameFileVerifierTests, Cyberpunk2077Game>
{
    private static readonly GamePath Exe = new(LocationId.Game, "bin/x64/Cyberpunk2077.exe");
    private static readonly GamePath Archive = new(LocationId.Game, "archive/pc/content/basegame_1_engine.archive");
    private static readonly GamePath Speech = new(LocationId.Game, "archive/pc/content/lang_speech.archive");
    private static readonly GamePath NewArchive = new(LocationId.Game, "archive/pc/content/basegame_5_new.archive");
    private static readonly GamePath ModFile = new(LocationId.Game, "bin/x64/plugins/mod.dll");

    private readonly UniversalStubbedGameLocator<Cyberpunk2077Game> _locator;
    private readonly FakeFileLists _gog;

    public GogGameFileVerifierTests(ITestOutputHelper helper) : base(helper)
    {
        _locator = ServiceProvider.GetServices<IGameLocator>().OfType<UniversalStubbedGameLocator<Cyberpunk2077Game>>().Single();
        _locator.LocatorIds = [StubbedFileHasherService.UnknownVersionLocatorId];
        _gog = (FakeFileLists)ServiceProvider.GetRequiredService<IGogFileListSource>();
    }

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddOSInterop()
            .AddRuntimeDependencies()
            .AddGenericGameSupport()
            .AddUniversalGameLocator<Cyberpunk2077Game>(new Version("1.61"), stores: [GameStore.GOG])
            .AddRedEngineGames()
            .AddSingleton<IGogFileListSource, FakeFileLists>();
    }

    private IStoreGameFileVerifier Verifier => ServiceProvider.GetServices<IStoreGameFileVerifier>().Single(v => v.Supports(GameInstallation));

    private async Task Write(GamePath path, string content)
    {
        var fullPath = GameInstallation.Locations.ToAbsolutePath(path);
        fullPath.Parent.CreateDirectory();
        await fullPath.WriteAllTextAsync(content);
    }

    private static string Md5(string content) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(content)));

    private static GogFile File(GamePath path, params string[] contents)
        => new(path.Path.ToString(), contents.Select(c => new GogFileVariant((ulong)Encoding.UTF8.GetByteCount(c), Md5(c))).ToArray());

    private GamePath[] ExternalChanges(Loadout.ReadOnly loadout)
    {
        loadout = loadout.Rebase();
        return LoadoutOverridesGroup.FindByOverridesFor(loadout.Db, loadout.Id)
            .SelectMany(overrides => overrides.AsLoadoutItemGroup().Children)
            .OfTypeLoadoutItemWithTargetPath()
            .Select(item => (GamePath)item.TargetPath)
            .ToArray();
    }

    private static ulong Build(LocatorId id) => ulong.Parse(id.Value);

    private async Task<Loadout.ReadOnly> AddGameCheckedWithGog()
    {
        await Write(Exe, "exe v1");
        await Write(Archive, "archive v1");
        await Write(Speech, "french speech");
        await Write(ModFile, "a mod the user copied in");

        _gog.Builds[Build(StubbedFileHasherService.UnknownVersionLocatorId)] =
        [
            File(Exe, "exe v1"),
            File(Archive, "archive v1"),
            // Depots of two languages ship different content for the same path
            File(Speech, "english speech", "french speech"),
        ];

        GameInstallation.LocatorResult.Store.Should().Be(GameStore.GOG);
        Verifier.GetType().Name.Should().Be("GogGameFileVerifier");
        (await Verifier.IsSignedIn()).Should().BeTrue("GOG lists the files of most games without a sign-in");
        var result = await Verifier.VerifyAndRecord(GameInstallation);
        result.Should().Be(new StoreGameFileVerification(StoreFiles: 3, MatchingFiles: 3, DifferentFiles: 0));

        return await CreateLoadout();
    }

    [Fact]
    public async Task FilesGogListsAreGameFiles()
    {
        var loadout = await AddGameCheckedWithGog();

        ExternalChanges(loadout).Should().BeEquivalentTo([ModFile], "only the file GOG doesn't list is an external change");

        var syncTree = await Synchronizer.BuildSyncTree(loadout.Rebase());
        syncTree[Exe].SourceItemType.Should().Be(LoadoutSourceItemType.Game);
        syncTree[Speech].SourceItemType.Should().Be(LoadoutSourceItemType.Game);

        LocalGameFile.All(Connection.Db).Should().OnlyContain(file => LocalGameFile.IsStoreConfirmed(file));
    }

    [Fact]
    public async Task GogUpdateOfManagedGameIsRecognised()
    {
        var loadout = await AddGameCheckedWithGog();

        await Write(Exe, "exe v2 from the patch");
        await Write(NewArchive, "archive added by the patch");
        GameInstallation.Locations.ToAbsolutePath(Archive).Delete();
        _locator.LocatorIds = [StubbedFileHasherService.UnknownUpdatedVersionLocatorId];
        _gog.Builds[Build(StubbedFileHasherService.UnknownUpdatedVersionLocatorId)] =
        [
            File(Exe, "exe v2 from the patch"),
            File(Speech, "english speech", "french speech"),
            File(NewArchive, "archive added by the patch"),
        ];

        loadout = await Synchronizer.Synchronize(loadout);

        _gog.Calls.Should().Be(2, "the update is checked without asking the user");
        ExternalChanges(loadout).Should().BeEquivalentTo([ModFile], "the patched files are game files, not external changes");

        var syncTree = await Synchronizer.BuildSyncTree(loadout.Rebase());
        syncTree[Exe].SourceItemType.Should().Be(LoadoutSourceItemType.Game);
        syncTree[NewArchive].SourceItemType.Should().Be(LoadoutSourceItemType.Game);
        syncTree.Should().NotContainKey(Archive, "GOG removed it");
    }

    [Fact]
    public async Task ModifiedGameFileIsNotConfirmed()
    {
        await Write(Exe, "exe changed by a mod");
        _gog.Builds[Build(StubbedFileHasherService.UnknownVersionLocatorId)] = [File(Exe, "exe v1")];

        var result = await Verifier.VerifyAndRecord(GameInstallation);

        result.Should().Be(new StoreGameFileVerification(StoreFiles: 1, MatchingFiles: 0, DifferentFiles: 1));
        LocalGameFile.All(Connection.Db).Should().BeEmpty();
    }

    [Fact]
    public async Task GogWantingASignInIsReported()
    {
        await Write(Exe, "exe v1");
        _gog.NeedsSignIn = true;

        var act = () => Verifier.VerifyAndRecord(GameInstallation);

        await act.Should().ThrowAsync<StoreSignInRequiredException>();
        LocalGameFile.All(Connection.Db).Should().BeEmpty();
    }

    [Fact]
    public async Task FileInAFolderWithOtherCapitalsIsRead()
    {
        await Write(new GamePath(LocationId.Game, "Archive/PC/content/basegame_5_new.archive"), "archive v1");
        _gog.Builds[Build(StubbedFileHasherService.UnknownVersionLocatorId)] = [File(NewArchive, "archive v1")];

        var result = await Verifier.VerifyAndRecord(GameInstallation);

        result.Should().Be(new StoreGameFileVerification(StoreFiles: 1, MatchingFiles: 1, DifferentFiles: 0));
    }

    private class FakeFileLists : IGogFileListSource
    {
        public Dictionary<ulong, GogFile[]> Builds { get; } = new();
        public bool NeedsSignIn { get; set; }
        public int Calls { get; private set; }

        public Task<GogFileList> GetFileList(ulong productId, ulong buildId, ulong[] dlcProductIds, CancellationToken cancellationToken)
        {
            Calls++;
            if (NeedsSignIn) return Task.FromResult(new GogFileList(true, false, null, null, []));
            return Task.FromResult(new GogFileList(false, false, "windows", "test", Builds[buildId]));
        }
    }
}
