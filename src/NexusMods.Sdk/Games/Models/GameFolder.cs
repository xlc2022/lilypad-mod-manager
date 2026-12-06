using NexusMods.MnemonicDB.Abstractions.Attributes;
using NexusMods.MnemonicDB.Abstractions.Models;

namespace NexusMods.Sdk.Games;

/// <summary>
/// A game folder the user pointed the app at, because no store locator found it. See <see cref="IGameFolderService"/>.
/// </summary>
/// <remarks>
/// Only the game and the path are stored. The store that installed the game, its version ids and its Proton prefix
/// are read from the folder every time games are located, so they follow store updates.
/// </remarks>
public partial class GameFolder : IModelDefinition
{
    private const string Namespace = "NexusMods.Games.GameFolder";

    /// <summary>
    /// The game in the folder.
    /// </summary>
    public static readonly GameIdAttribute Game = new(Namespace, nameof(Game)) { IsIndexed = true };

    /// <summary>
    /// Full path of the game's top folder.
    /// </summary>
    public static readonly StringAttribute Path = new(Namespace, nameof(Path)) { IsIndexed = true };
}
