using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Games.TestFramework;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.Networking.NexusWebApi;
using NexusMods.Networking.NexusWebApi.Errors;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;
using CollectionStatus = NexusMods.Abstractions.NexusModsLibrary.Models.CollectionStatus;

namespace NexusMods.Collections.Tests;

/// <summary>
/// Listing and unlisting a collection that was shared from the app.
/// </summary>
public class SharedCollectionStatusTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<SharedCollectionStatusTests>(helper)
{
    /// <summary>
    /// Refuses every status change.
    /// </summary>
    public class RefusingClient : DispatchProxy
    {
        protected override object Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(IGraphQlClient.ChangeCollectionStatus)) throw new NotSupportedException(method?.Name);

            KeyValuePair<ErrorCode, IGraphQlError>[] errors = [new(NotFound.Code, new NotFound { Message = "Collection not found" })];
            GraphQlResult<NoData, NotFound> result = errors;
            return ValueTask.FromResult(result);
        }
    }

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services).AddSingleton(DispatchProxy.Create<IGraphQlClient, RefusingClient>());
    }

    [Fact]
    public async Task ARefusedChangeIsReportedAndNotStored()
    {
        var loadout = await CreateLoadout();
        EntityId group, collection;
        using (var tx = Connection.BeginTransaction())
        {
            var user = tx.TempId();
            tx.Add(user, User.Name, "me");
            tx.Add(user, User.NexusId, 42UL);

            collection = tx.TempId();
            tx.Add(collection, CollectionMetadata.CollectionId, CollectionId.From(7));
            tx.Add(collection, CollectionMetadata.Slug, CollectionSlug.From("abc"));
            tx.Add(collection, CollectionMetadata.Name, "Shared");
            tx.Add(collection, CollectionMetadata.GameId, GameInstallation.Game.NexusModsGameId.Value);
            tx.Add(collection, CollectionMetadata.Author, user);
            tx.Add(collection, CollectionMetadata.Status, CollectionStatus.Unlisted);

            group = tx.TempId();
            tx.Add(group, LoadoutItem.Name, "Shared");
            tx.Add(group, LoadoutItem.Loadout, loadout.Id);
            tx.Add(group, LoadoutItemGroup.Group, Null.Instance);
            tx.Add(group, CollectionGroup.IsReadOnly, false);
            tx.Add(group, ManagedCollectionLoadoutGroup.Collection, collection);
            tx.Add(group, ManagedCollectionLoadoutGroup.CurrentRevisionNumber, RevisionNumber.From(2));
            tx.Add(group, ManagedCollectionLoadoutGroup.LastUploadDate, DateTimeOffset.UnixEpoch);

            var commit = await tx.Commit();
            (group, collection) = (commit[group], commit[collection]);
        }

        var result = await CollectionCreator.ChangeCollectionStatus(ServiceProvider, ManagedCollectionLoadoutGroupId.From(group), CollectionStatus.Listed, CancellationToken.None);

        result.TryGetData(out _).Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Value.Message.Should().Be("Collection not found");
        CollectionMetadata.Load(Connection.Db, collection).Status.Value.Should().Be(CollectionStatus.Unlisted);
    }
}
