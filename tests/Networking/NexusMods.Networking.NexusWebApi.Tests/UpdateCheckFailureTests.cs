using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.DTOs;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Networking.ModUpdates;
using NexusMods.Networking.ModUpdates.Mixins;
using NexusMods.Networking.NexusWebApi.Errors;
using NexusMods.Networking.NexusWebApi.UpdateFilters;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.NexusModsApi;
using NexusMods.Paths;
using NSubstitute;

namespace NexusMods.Networking.NexusWebApi.Tests;

/// <summary>
/// One mod or game that can't be checked must not stop the update check of the others.
/// </summary>
public class UpdateCheckFailureTests(IConnection connection)
{
    private async Task<NexusModsModPageMetadata.ReadOnly> AddPage(ModUid uid)
    {
        using var tx = connection.BeginTransaction();
        var page = new NexusModsModPageMetadata.New(tx)
        {
            Uid = uid,
            Name = $"Mod {uid.ModId}",
            GameDomain = GameDomain.From($"game{uid.GameId}"),
            UpdatedAt = DateTimeOffset.UnixEpoch,
            DataUpdatedAt = DateTimeOffset.UnixEpoch,
        };
        var result = await tx.Commit();
        return result.Remap(page);
    }

    [Fact]
    public async Task PagesThatCanBeAskedForAreUpdated()
    {
        var gameId = NexusModsGameId.From(4001);
        var working = await AddPage(new ModUid(ModId.From(1), gameId));
        var broken = await AddPage(new ModUid(ModId.From(2), gameId));
        var removed = await AddPage(new ModUid(ModId.From(3), gameId));

        var graphQl = Substitute.For<IGraphQlClient>();
        var mod = Substitute.For<IMod>();
        mod.Uid.Returns(working.Uid.ToV2Api());
        mod.Name.Returns("New name");
        mod.Game.DomainName.Returns("game4001");
        mod.UpdatedAt.Returns(DateTimeOffset.UnixEpoch);
        graphQl.QueryMod(ModId.From(1), gameId, Arg.Any<CancellationToken>()).Returns(new GraphQlResult<IMod, NotFound>(mod));
        graphQl.QueryModFiles(ModId.From(1), gameId, Arg.Any<CancellationToken>()).Returns(new GraphQlResult<IModFile[], NotFound>(Array.Empty<IModFile>()));
        graphQl.QueryMod(ModId.From(2), gameId, Arg.Any<CancellationToken>()).Returns<GraphQlResult<IMod, NotFound>>(_ => throw new HttpRequestException("broken"));
        graphQl.QueryMod(ModId.From(3), gameId, Arg.Any<CancellationToken>()).Returns(new GraphQlResult<IMod, NotFound>(new NotFound { Message = "removed" }));

        var result = new PerFeedCacheUpdaterResult<PageMetadataMixin> { OutOfDateItems = [working, broken, removed] };
        using (var tx = connection.BeginTransaction())
        {
            await RunUpdateCheck.UpdateModFilesForOutdatedPages(connection.Db, tx, NullLogger.Instance, graphQl, result, CancellationToken.None);
            await tx.Commit();
        }

        result.FailedItems.Select(item => item.GetModPageId()).Should().BeEquivalentTo([broken.Uid, removed.Uid]);
        var db = connection.Db;
        NexusModsModPageMetadata.Load(db, working.Id).Name.Should().Be("New name");
        NexusModsModPageMetadata.Load(db, broken.Id).DataUpdatedAt.Should().Be(DateTimeOffset.UnixEpoch, "it has to be asked for again");
        NexusModsModPageMetadata.Load(db, removed.Id).DataUpdatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), "asking again on every check is pointless");
    }

    [Fact]
    public async Task GameWhoseListFailsDoesNotStopTheOthers()
    {
        var workingGame = NexusModsGameId.From(4002);
        var brokenGame = NexusModsGameId.From(4003);
        var working = await AddPage(new ModUid(ModId.From(1), workingGame));
        var broken = await AddPage(new ModUid(ModId.From(1), brokenGame));

        var mappingCache = Substitute.For<IGameDomainToGameIdMappingCache>();
        mappingCache[Arg.Any<NexusModsGameId>()].Returns(call => GameDomain.From($"game{call.Arg<NexusModsGameId>()}"));
        var apiClient = Substitute.For<INexusApiClient>();
        apiClient.ModUpdatesAsync(Arg.Any<string>(), Arg.Any<PastTime>(), Arg.Any<CancellationToken>())
            .Returns(new Response<ModUpdate[]> { Data = [], Metadata = null!, StatusCode = HttpStatusCode.OK });
        apiClient.ModUpdatesAsync("game4003", Arg.Any<PastTime>(), Arg.Any<CancellationToken>())
            .Returns<Response<ModUpdate[]>>(_ => throw new HttpRequestException("broken"));

        var result = await RunUpdateCheck.CheckForModPagesWhichNeedUpdating(connection.Db, apiClient, mappingCache, NullLogger.Instance);

        result.FailedItems.Select(item => item.GetModPageId()).Should().Equal(broken.Uid);
        result.OutOfDateItems.Concat(result.UndeterminedItems).Select(item => item.GetModPageId()).Should().Contain(working.Uid).And.NotContain(broken.Uid);
    }

    [Fact]
    public async Task UpdatesAreReportedForTheirOwnGameOnly()
    {
        var gameId = NexusModsGameId.From(4004);
        var page = await AddPage(new ModUid(ModId.From(1), gameId));
        using (var tx = connection.BeginTransaction())
        {
            var installed = AddFile(tx, FileId.From(1), DateTimeOffset.UnixEpoch);
            _ = AddFile(tx, FileId.From(2), DateTimeOffset.UnixEpoch.AddDays(1));
            _ = new NexusModsLibraryItem.New(tx, out var id)
            {
                FileMetadataId = installed,
                ModPageMetadataId = page,
                LibraryItem = new LibraryItem.New(tx, id) { Name = "Installed" },
            };
            await tx.Commit();
        }

        using var service = new ModUpdateService(connection, Substitute.For<INexusApiClient>(), Substitute.For<IGameDomainToGameIdMappingCache>(),
            NullLogger<ModUpdateService>.Instance, Substitute.For<IGraphQlClient>(), TimeProvider.System, new ModUpdateFilterService(connection), Substitute.For<ILoginManager>());
        service.NotifyForUpdates();

        HasUpdates(gameId).Should().BeTrue();
        HasUpdates(NexusModsGameId.From(4005)).Should().BeFalse("only another game has an update");

        bool HasUpdates(NexusModsGameId game)
        {
            var latest = false;
            using var subscription = service.HasAnyUpdatesObservable(game).Subscribe(value => latest = value);
            return latest;
        }

        NexusModsFileMetadata.New AddFile(ITransaction tx, FileId fileId, DateTimeOffset uploadedAt) => new(tx)
        {
            Uid = new FileUid(fileId, gameId),
            ModPageId = page,
            Name = "The mod",
            Version = $"{fileId}.0",
            UploadedAt = uploadedAt,
            Size = Size.One,
        };
    }
}
