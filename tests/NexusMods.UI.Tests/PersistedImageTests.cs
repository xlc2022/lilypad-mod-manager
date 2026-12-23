using System.Net;
using FluentAssertions;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.NexusModsApi;
using NexusMods.Sdk.Resources;

namespace NexusMods.UI.Tests;

[CollectionDefinition(nameof(PersistedImageTests), DisableParallelization = true)]
public class PersistedImageTestCollection;

// changes the time zone of the process
[Collection(nameof(PersistedImageTests))]
public class PersistedImageTests(IServiceProvider provider) : AUiTest(provider)
{
    [Theory]
    [InlineData("America/New_York")]
    [InlineData("Europe/Berlin")]
    public async Task ImagesWithoutAnExpiryAreStoredInEveryTimeZone(string timeZone)
    {
        EntityId modPage;
        {
            using var tx = Connection.BeginTransaction();
            var id = tx.TempId();
            tx.Add(id, NexusModsModPageMetadata.Uid, new ModUid(ModId.From(1), NexusModsGameId.From(123456)));
            tx.Add(id, NexusModsModPageMetadata.Name, "Mod");
            modPage = (await tx.Commit())[id];
        }

        var handler = new ImageServer();
        var loader = new HttpLoader(new HttpClient(handler)).PersistInDb(
            connection: Connection,
            referenceAttribute: NexusModsModPageMetadata.ThumbnailResource,
            identifierToHash: static uri => uri.ToString().xxHash3AsUtf8(),
            identifierToEntityId: _ => modPage,
            partitionId: PartitionId.User(123)
        );

        var previous = Environment.GetEnvironmentVariable("TZ");
        try
        {
            // only has an effect on Linux
            Environment.SetEnvironmentVariable("TZ", timeZone);
            TimeZoneInfo.ClearCachedData();

            for (var i = 0; i < 2; i++)
            {
                var resource = await loader.LoadResourceAsync(new Uri("https://example.com/image.webp"), CancellationToken.None);
                resource.Data.Should().Equal(ImageServer.Image);
                resource.ExpiresAt.Should().Be(DateTimeOffset.MaxValue);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", previous);
            TimeZoneInfo.ClearCachedData();
        }

        handler.NumRequests.Should().Be(1, because: "the second time the image comes from the database");
    }

    private class ImageServer : HttpMessageHandler
    {
        public static readonly byte[] Image = [1, 2, 3];
        public int NumRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            NumRequests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Image) });
        }
    }
}
