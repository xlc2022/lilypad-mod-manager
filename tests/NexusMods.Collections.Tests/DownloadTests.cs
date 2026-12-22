using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Networking.HttpDownloader;
using NexusMods.Networking.NexusWebApi;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Hashes;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.NexusModsApi;
using Xunit.Abstractions;

namespace NexusMods.Collections.Tests;

/// <summary>
/// Downloads from a server that the test plays.
/// </summary>
public class DownloadTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<DownloadTests>(helper)
{
    private class Server : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Respond { get; set; } = () => throw new NotSupportedException("The test didn't set an answer");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = Respond();
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private readonly Server _server = new();

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services).AddSingleton(_ => new HttpClient(_server));
    }

    private static byte[] Zip(string name, string text)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry(name).Open()))
            writer.Write(text);
        return stream.ToArray();
    }

    private static HttpResponseMessage FileAnswer(byte[] contents, string? contentDisposition = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(contents) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        if (contentDisposition is not null) response.Content.Headers.TryAddWithoutValidation("Content-Disposition", contentDisposition);
        return response;
    }

    [Fact]
    public async Task ANexusModsDownloadKeepsItsFileName()
    {
        _server.Respond = () => FileAnswer(Zip("script.reds", "// script"));

        NexusModsFileMetadata.ReadOnly metadata;
        using (var tx = Connection.BeginTransaction())
        {
            var gameId = GameInstallation.Game.NexusModsGameId.Value;
            var page = new NexusModsModPageMetadata.New(tx)
            {
                Uid = new ModUid(ModId.From(1234), gameId),
                Name = "Nice Script Mod",
                GameDomain = GameDomain.From("cyberpunk2077"),
                UpdatedAt = DateTimeOffset.UnixEpoch,
                DataUpdatedAt = DateTimeOffset.UnixEpoch,
            };
            var file = new NexusModsFileMetadata.New(tx)
            {
                Uid = new FileUid(FileId.From(5678), gameId),
                Name = "Main file",
                Version = "1.0",
                UploadedAt = DateTimeOffset.UnixEpoch,
                ModPageId = page,
            };
            metadata = (await tx.Commit()).Remap(file);
        }

        await using var destination = TemporaryFileManager.CreateFile();
        var download = HttpDownloadJob.Create(
            ServiceProvider,
            uri: new Uri("https://example.com/3333/1234/Nice%20Script%20Mod-1234-1-0-1664414660.zip?md5=abc&expires=1"),
            downloadPage: new Uri("https://example.com/"),
            destination: destination
        );
        var libraryFile = await LibraryService.AddDownload(NexusModsDownloadJob.Create(ServiceProvider, download, metadata));

        libraryFile.FileName.ToString().Should().Be("Nice Script Mod-1234-1-0-1664414660.zip");
        libraryFile.AsLibraryItem().Name.Should().Be("Main file");

        // Cyberpunk 2077 scripts go into a folder named after the mod
        var loadout = await CreateLoadout();
        await LoadoutManager.InstallItem(libraryFile.AsLibraryItem(), loadout);
        LoadoutItem.FindByLoadout(Connection.Db, loadout).OfTypeLoadoutItemWithTargetPath()
            .Select(x => (GamePath)x.TargetPath)
            .Should().Equal(new GamePath(LocationId.Game, "r6/scripts/Nice Script Mod/script.reds"));
    }

    [Theory]
    [InlineData("attachment; filename=\"Some Mod.zip\"", "Some Mod.zip")]
    [InlineData("attachment; filename=SomeMod.zip", "SomeMod.zip")]
    [InlineData("attachment; filename=\"plain.zip\"; filename*=UTF-8''na%C3%AFve.zip", "naïve.zip")]
    public async Task ADownloadFromAnotherSiteGetsTheNameTheServerSends(string header, string expected)
    {
        var contents = Zip("a.txt", "a");
        var download = await AddExternalDownload(contents);
        _server.Respond = () => FileAnswer(contents, header);

        await Download(download);

        var libraryFile = LibraryFile.FindByMd5(Connection.Db, download.Md5).Single();
        libraryFile.FileName.ToString().Should().Be(expected);
        libraryFile.AsLibraryItem().Name.Should().Be(expected);
    }

    [Fact]
    public async Task AnUnreachableOrBusyServerDoesNotMakeADownloadManual()
    {
        var download = await AddExternalDownload(Zip("a.txt", "a"));

        _server.Respond = () => throw new HttpRequestException("No route to host");
        await FluentActions.Awaiting(() => Download(download)).Should().ThrowAsync<HttpRequestException>();
        download.Rebase(Connection.Db).IsManualOnly.Should().BeFalse();

        _server.Respond = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        await FluentActions.Awaiting(() => Download(download)).Should().ThrowAsync<HttpRequestException>();
        download.Rebase(Connection.Db).IsManualOnly.Should().BeFalse();

        await FluentActions.Awaiting(() => Download(download, new CancellationToken(canceled: true))).Should().ThrowAsync<OperationCanceledException>();
        download.Rebase(Connection.Db).IsManualOnly.Should().BeFalse();
    }

    [Fact]
    public async Task AWebPageInsteadOfAFileMakesADownloadManual()
    {
        var download = await AddExternalDownload(Zip("a.txt", "a"));
        _server.Respond = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html/>", mediaType: MediaTypeHeaderValue.Parse("text/html")) };

        await Download(download);

        download.Rebase(Connection.Db).IsManualOnly.Should().BeTrue();
    }

    private async Task Download(CollectionDownloadExternal.ReadOnly download, CancellationToken cancellationToken = default)
    {
        await ServiceProvider.GetRequiredService<CollectionDownloader>().Download(download, cancellationToken);
    }

    private async Task<CollectionDownloadExternal.ReadOnly> AddExternalDownload(byte[] contents)
    {
        using var tx = Connection.BeginTransaction();
        var user = tx.TempId();
        tx.Add(user, User.Name, "curator");
        tx.Add(user, User.NexusId, 42UL);

        var collection = tx.TempId();
        tx.Add(collection, CollectionMetadata.CollectionId, CollectionId.From(7));
        tx.Add(collection, CollectionMetadata.Slug, CollectionSlug.From("abc"));
        tx.Add(collection, CollectionMetadata.Name, "Test collection");
        tx.Add(collection, CollectionMetadata.GameId, GameInstallation.Game.NexusModsGameId.Value);
        tx.Add(collection, CollectionMetadata.Author, user);

        var revision = tx.TempId();
        tx.Add(revision, CollectionRevisionMetadata.RevisionId, RevisionId.From(70));
        tx.Add(revision, CollectionRevisionMetadata.RevisionNumber, RevisionNumber.From(3));
        tx.Add(revision, CollectionRevisionMetadata.Collection, collection);

        var download = tx.TempId();
        tx.Add(download, CollectionDownload.CollectionRevision, revision);
        tx.Add(download, CollectionDownload.Name, "Some mod");
        tx.Add(download, CollectionDownload.IsOptional, false);
        tx.Add(download, CollectionDownload.ArrayIndex, 0);
        tx.Add(download, CollectionDownloadExternal.Md5, Md5Value.From(MD5.HashData(contents)));
        tx.Add(download, CollectionDownloadExternal.Size, Size.FromLong(contents.Length));
        tx.Add(download, CollectionDownloadExternal.Uri, new Uri("https://example.com/download"));

        var result = await tx.Commit();
        return CollectionDownloadExternal.Load(result.Db, result[download]);
    }
}
