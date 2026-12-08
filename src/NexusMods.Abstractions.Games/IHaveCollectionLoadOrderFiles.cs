using NexusMods.Sdk.Games;

namespace NexusMods.Abstractions.Games;

/// <summary>
/// A game whose load orders live in files in the game folder, and which can write them for a collection made with
/// Vortex. The files are installed with the collection, so the game loads its mods in the curators' order.
/// </summary>
public interface IHaveCollectionLoadOrderFiles
{
    /// <summary>
    /// The files that apply a collection's named load orders.
    /// </summary>
    /// <param name="loadOrders">The entry ids of each named load order the collection carries, by load order id.</param>
    IReadOnlyList<(GamePath Path, string Text)> CollectionLoadOrderFiles(IReadOnlyDictionary<string, IReadOnlyList<string>> loadOrders);
}
