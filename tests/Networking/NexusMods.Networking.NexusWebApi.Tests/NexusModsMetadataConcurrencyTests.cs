using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Networking.NexusWebApi.Errors;
using NexusMods.Sdk.NexusModsApi;
using NSubstitute;

namespace NexusMods.Networking.NexusWebApi.Tests;

public class NexusModsMetadataConcurrencyTests(IServiceProvider services, IConnection connection)
{
    [Fact]
    public async Task ConcurrentDownloadsShareOneModPage()
    {
        var uid = new ModUid(ModId.From(456), NexusModsGameId.From(3333));
        var mod = Substitute.For<IMod>();
        mod.Uid.Returns(uid.ToV2Api());
        mod.Name.Returns("One mod with two files");
        mod.Game.DomainName.Returns("cyberpunk2077");
        mod.UpdatedAt.Returns(DateTimeOffset.UnixEpoch);

        var graphQl = Substitute.For<IGraphQlClient>();
        var queryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        graphQl.QueryMod(uid.ModId, uid.GameId).Returns(new GraphQlResult<IMod, NotFound>(mod));
        // The page record is staged before this query. Holding it open makes both unguarded callers stage a record.
        graphQl.QueryModFiles(uid.ModId, uid.GameId).Returns(_ => ResolveFiles());

        var library = CreateLibrary(graphQl);

        var first = library.GetOrAddModPage(uid.ModId, uid.GameId);
        await queryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = library.GetOrAddModPage(uid.ModId, uid.GameId);
        finishQuery.SetResult();
        var pages = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(NexusModsModPageMetadata.FindByUid(connection.Db, uid));
        Assert.Equal(pages[0].Id, pages[1].Id);

        async ValueTask<GraphQlResult<IModFile[], NotFound>> ResolveFiles()
        {
            queryStarted.TrySetResult();
            await finishQuery.Task;
            return new GraphQlResult<IModFile[], NotFound>(Array.Empty<IModFile>());
        }
    }

    [Fact]
    public async Task ConcurrentRequestsShareOneFileRecord()
    {
        var modUid = new ModUid(ModId.From(457), NexusModsGameId.From(3333));
        var fileUid = new FileUid(FileId.From(100), modUid.GameId);
        var mod = Substitute.For<IMod>();
        mod.Uid.Returns(modUid.ToV2Api());
        mod.Name.Returns("Mod with a missing file record");
        mod.Game.DomainName.Returns("cyberpunk2077");
        mod.UpdatedAt.Returns(DateTimeOffset.UnixEpoch);

        var file = Substitute.For<IModFile>();
        file.Name.Returns("Mod file");
        file.Version.Returns("1.0");
        file.SizeInBytes.Returns("123");
        file.Date.Returns(0);

        var graphQl = Substitute.For<IGraphQlClient>();
        graphQl.QueryMod(modUid.ModId, modUid.GameId).Returns(new GraphQlResult<IMod, NotFound>(mod));
        graphQl.QueryModFiles(modUid.ModId, modUid.GameId).Returns(new GraphQlResult<IModFile[], NotFound>(Array.Empty<IModFile>()));
        var queryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        graphQl.QueryModFile(fileUid.FileId, fileUid.GameId).Returns(_ => ResolveFile());
        var library = CreateLibrary(graphQl);
        var page = await library.GetOrAddModPage(modUid.ModId, modUid.GameId);

        var first = library.GetOrAddFile(fileUid.FileId, page);
        await queryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = library.GetOrAddFile(fileUid.FileId, page);
        finishQuery.SetResult();
        var files = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(NexusModsFileMetadata.FindByUid(connection.Db, fileUid));
        Assert.Equal(files[0].Id, files[1].Id);

        async ValueTask<GraphQlResult<IModFile, NotFound>> ResolveFile()
        {
            queryStarted.TrySetResult();
            await finishQuery.Task;
            return new GraphQlResult<IModFile, NotFound>(file);
        }
    }

    private NexusModsLibrary CreateLibrary(IGraphQlClient graphQl)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(Arg.Any<Type>()).Returns(call =>
            call.Arg<Type>() == typeof(IGraphQlClient) ? graphQl : services.GetService(call.Arg<Type>()));
        return new NexusModsLibrary(provider);
    }
}
