using System.Reactive.Linq;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.App.UI.Pages;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.NexusModsApi;

namespace NexusMods.UI.Tests.Pages;

public class LibraryItemCountTests(IServiceProvider provider) : AUiTest(provider)
{
    private static readonly NexusModsGameId OtherGameId = NexusModsGameId.From(987654);

    [Fact]
    public async Task CountStartsWithTheWholeLibrary()
    {
        // a game that no other test adds mods for
        var game = NSubstitute.Substitute.For<IGameData>();
        NSubstitute.SubstituteExtensions.Returns(game.NexusModsGameId, OtherGameId);
        var filter = new LibraryFilter(default, game);

        // three mod pages, one of them with two files
        var firstPage = await AddModPage(1);
        await AddLibraryItem(firstPage);
        await AddLibraryItem(firstPage);
        await AddLibraryItem(await AddModPage(2));
        await AddLibraryItem(await AddModPage(3));

        var dataProvider = Provider.GetServices<ILibraryDataProvider>().OfType<NexusModsDataProvider>().Single();
        var counts = new List<int>();
        using var _ = dataProvider.CountLibraryItems(filter).Subscribe(count =>
        {
            lock (counts) counts.Add(count);
        });

        await Eventually(() => GetCounts().Should().HaveCountGreaterThan(1));
        GetCounts().Should().OnlyContain(count => count == 3);

        await AddLibraryItem(await AddModPage(4));
        await Eventually(() => GetCounts().Should().EndWith(4));
        GetCounts().Should().OnlyContain(count => count == 3 || count == 4);

        int[] GetCounts()
        {
            lock (counts) return counts.ToArray();
        }
    }

    private async Task<EntityId> AddModPage(uint modId)
    {
        using var tx = Connection.BeginTransaction();
        var id = tx.TempId();
        tx.Add(id, NexusModsModPageMetadata.Uid, new ModUid(ModId.From(modId), OtherGameId));
        tx.Add(id, NexusModsModPageMetadata.Name, $"Mod {modId}");
        var result = await tx.Commit();
        return result[id];
    }

    private async Task AddLibraryItem(EntityId modPage)
    {
        using var tx = Connection.BeginTransaction();
        var id = tx.TempId();
        tx.Add(id, LibraryItem.Name, "File");
        tx.Add(id, NexusModsLibraryItem.FileMetadata, modPage);
        tx.Add(id, NexusModsLibraryItem.ModPageMetadata, modPage);
        await tx.Commit();
    }
}
