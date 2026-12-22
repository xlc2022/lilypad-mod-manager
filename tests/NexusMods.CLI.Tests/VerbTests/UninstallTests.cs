using FluentAssertions;
using NexusMods.Abstractions.Loadouts;
using NexusMods.App.Commandline;
using NexusMods.DataModel;
using NexusMods.Sdk;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.ProxyConsole;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace NexusMods.CLI.Tests.VerbTests;

public class UninstallTests(IServiceProvider provider, IConnection connection) : AVerbTest(provider)
{
    private async Task<IDb> DatabaseWithLoadout(GameInstallation installation)
    {
        using var tx = connection.BeginTransaction();
        var metadata = new GameInstallMetadata.New(tx)
        {
            Path = installation.LocatorResult.Path.ToString(),
            Name = installation.Game.DisplayName,
            Store = installation.LocatorResult.Store,
            GameId = installation.Game.NexusModsGameId.Value,
        };
        _ = new Loadout.New(tx)
        {
            Name = "Loadout",
            ShortName = "A",
            InstallationId = metadata,
            LoadoutKind = LoadoutKind.Default,
            Revision = 0,
            GameVersion = VanityVersion.From("Unknown"),
        };
        return (await tx.Commit()).Db;
    }

    private static IGameRegistry Registry(GameInstallation? installation)
    {
        var registry = Substitute.For<IGameRegistry>();
        registry.TryGetGameInstallation(default, out _).ReturnsForAnyArgs(call =>
        {
            call[1] = installation;
            return installation is not null;
        });
        return registry;
    }

    [Fact]
    public async Task GamesAreRevertedSkippedOrReported()
    {
        var installation = await CreateInstall();
        var db = await DatabaseWithLoadout(installation);
        var synchronizer = Substitute.For<ISynchronizerService>();
        (await CleanupVerbs.RevertGames(new LoggingRenderer(), db, Registry(installation), synchronizer)).Should().BeTrue();
        await synchronizer.ReceivedWithAnyArgs(1).UnManage(default!);

        // A game that is no longer installed doesn't stop the uninstall
        var renderer = new LoggingRenderer();
        synchronizer.ClearReceivedCalls();
        (await CleanupVerbs.RevertGames(renderer, db, Registry(null), synchronizer)).Should().BeTrue();
        renderer.Logs.OfType<Text>().Should().ContainSingle().Which.Template.Should().StartWith("Skipped");
        await synchronizer.DidNotReceiveWithAnyArgs().UnManage(default!);

        // One that can't be reverted does
        synchronizer.UnManage(default!).ThrowsAsyncForAnyArgs(new IOException("a file is in use"));
        (await CleanupVerbs.RevertGames(new LoggingRenderer(), db, Registry(installation), synchronizer)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyOwnFilesAreDeletedFromTheStorageFolder(bool hasOtherFiles)
    {
        await using var temporary = TemporaryFileManager.CreateFolder();
        var storage = temporary.Path / "storage";
        var other = storage / "OtherGame";
        storage.CreateDirectory();
        string[] own = ["5f0c9a52-1111-4000-8000-000000000000.nx", "5f0c9a52-2222-4000-8000-000000000000.nx.writing", "apply-5f0c9a52-3333-4000-8000-000000000000.journal"];
        foreach (var name in own) await (storage / name).WriteAllTextAsync("");
        if (hasOtherFiles)
        {
            other.CreateDirectory();
            await (other / "save.dat").WriteAllTextAsync("");
            await (storage / "drawing.nx").WriteAllTextAsync("");
        }

        var files = StorageFolder.FindOwnFiles(storage);
        files.Select(file => file.FileName.ToString()).Should().BeEquivalentTo(own);
        (await CleanupVerbs.DeleteRemainingFilesUnix(new LoggingRenderer(), files, [], [storage])).Should().BeTrue();

        storage.DirectoryExists().Should().Be(hasOtherFiles);
        (other / "save.dat").FileExists.Should().Be(hasOtherFiles);
        (storage / "drawing.nx").FileExists.Should().Be(hasOtherFiles);
    }
}
