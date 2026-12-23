using System.Globalization;
using FluentAssertions;
using NexusMods.Abstractions.Collections.Json;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Networking.NexusWebApi.Errors;
using NexusMods.Paths;
using NexusMods.Sdk.NexusModsApi;
using NSubstitute;

namespace NexusMods.Networking.NexusWebApi.Tests;

public class CollectionImportTests(IServiceProvider services, IConnection connection)
{
    private static readonly NexusModsGameId GameId = NexusModsGameId.From(3333);
    private static readonly GameDomain Domain = GameDomain.From("cyberpunk2077");
    private static readonly ModId ModId = ModId.From(901);

    private static Mod CollectionMod(FileId fileId, Size size) => new()
    {
        Name = $"File {fileId}",
        Version = "1.0",
        DomainName = Domain,
        Source = new Abstractions.Collections.Json.ModSource { Type = ModSourceType.NexusMods, ModId = ModId, FileId = fileId, FileSize = size },
    };

    private static CollectionRoot Collection(params Mod[] mods) => new()
    {
        Info = new CollectionInfo { Name = "Collection", DomainName = Domain },
        Mods = mods,
    };

    private static ICollectionRevision Revision(int id)
    {
        var revision = Substitute.For<ICollectionRevision>();
        revision.Id.Returns(id);
        revision.RevisionNumber.Returns(1);
        revision.TotalSize.Returns("100");
        revision.OverallRating.Returns("87.5");
        revision.Status.Returns("published");
        revision.RevisionStatus.Returns("published");
        return revision;
    }

    private static ICollection CollectionInfo(int id)
    {
        var collection = Substitute.For<ICollection>();
        collection.Id.Returns(id);
        collection.Slug.Returns($"slug{id}");
        collection.Name.Returns("Collection");
        collection.Summary.Returns("");
        collection.Game.Id.Returns((int)GameId.Value);
        collection.Category.Name.Returns("Category");
        collection.User.Name.Returns("Author");
        collection.User.MemberId.Returns(id);
        collection.User.Avatar.Returns("https://avatars.example/1");
        return collection;
    }

    private static IModFile ModFile(FileId fileId)
    {
        var file = Substitute.For<IModFile>();
        file.Uid.Returns(new FileUid(fileId, GameId).ToV2Api());
        file.Name.Returns($"File {fileId}");
        file.Version.Returns("1.0");
        file.SizeInBytes.Returns("123");
        file.Mod.Uid.Returns(new ModUid(ModId, GameId).ToV2Api());
        file.Mod.Name.Returns("Mod");
        file.Mod.Game.DomainName.Returns(Domain.Value);
        return file;
    }

    [Fact]
    public async Task CollectionWithARemovedFileIsAdded()
    {
        var hidden = FileId.From(1);
        var removed = FileId.From(2);
        var hiddenFile = ModFile(hidden);
        var graphQl = Substitute.For<IGraphQlClient>();
        graphQl.QueryModFile(hidden, GameId, Arg.Any<CancellationToken>()).Returns(new GraphQlResult<IModFile, NotFound>(hiddenFile));
        graphQl.QueryModFile(removed, GameId, Arg.Any<CancellationToken>()).Returns(new GraphQlResult<IModFile, NotFound>(new NotFound { Message = "removed" }));

        var revision = await CreateLibrary(graphQl).AddCollectionToDatabase(
            Collection(CollectionMod(hidden, Size.One), CollectionMod(removed, Size.MB)), CollectionInfo(901), Revision(901), CancellationToken.None);

        var downloads = CollectionDownloadNexusMods.All(connection.Db)
            .Where(download => download.AsCollectionDownload().CollectionRevision.Id == revision.Id)
            .ToDictionary(download => download.FileUid.FileId);
        downloads.Should().HaveCount(2);
        downloads[hidden].IsUnavailable.Should().BeFalse("asked for on its own, Nexus Mods still returns it");
        downloads[removed].IsUnavailable.Should().BeTrue();
        downloads[removed].FileMetadata.Name.Should().Be($"File {removed}");
        downloads[removed].FileMetadata.Size.Value.Should().Be(Size.MB.Value);
        downloads[removed].FileMetadata.ModPage.Id.Should().Be(downloads[hidden].FileMetadata.ModPage.Id, "both files are of the same mod");
    }

    [Fact]
    public async Task RatingDoesNotDependOnTheSystemLanguage()
    {
        var culture = CultureInfo.CurrentCulture;
        CollectionRevisionMetadata.ReadOnly revision;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            revision = await CreateLibrary(Substitute.For<IGraphQlClient>()).AddCollectionToDatabase(Collection(), CollectionInfo(902), Revision(902), CancellationToken.None);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        CollectionRevisionMetadata.OverallRating.TryGetValue(revision, out var rating).Should().BeTrue();
        rating.Should().BeApproximately(0.875f, 0.0001f);
    }

    [Fact]
    public void UploadedManifestHasFileSizesInKilobytes()
    {
        var payload = NexusModsLibrary.ManifestToPayload(Collection(CollectionMod(FileId.From(1), Size.GB * 5), CollectionMod(FileId.From(2), Size.One)));

        payload.CollectionManifest.Mods.Select(mod => mod.Source.FileSize).Should().Equal(5 * 1024 * 1024, 1);
    }

    private NexusModsLibrary CreateLibrary(IGraphQlClient graphQl)
    {
        var mappingCache = Substitute.For<IGameDomainToGameIdMappingCache>();
        mappingCache[Domain].Returns(GameId);
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(Arg.Any<Type>()).Returns(call =>
            call.Arg<Type>() == typeof(IGraphQlClient) ? graphQl :
            call.Arg<Type>() == typeof(IGameDomainToGameIdMappingCache) ? mappingCache :
            services.GetService(call.Arg<Type>()));
        return new NexusModsLibrary(provider);
    }
}
