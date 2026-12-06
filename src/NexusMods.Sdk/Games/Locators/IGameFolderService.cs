using JetBrains.Annotations;
using NexusMods.Paths;

namespace NexusMods.Sdk.Games;

/// <summary>
/// Adds games from folders the user picks, for copies that no store locator finds (a Steam library the app doesn't
/// see, a GOG offline install, a copied folder).
/// </summary>
[PublicAPI]
public interface IGameFolderService
{
    /// <summary>
    /// Looks for supported games in <paramref name="folder"/>, in the folders above it and in the folders directly
    /// inside it. Changes nothing.
    /// </summary>
    GameFolderCheck Check(AbsolutePath folder);

    /// <summary>
    /// Remembers the folder of <paramref name="candidate"/> and returns the game installation for it.
    /// </summary>
    /// <exception cref="GameFolderException">The game can't be added; the message says why in plain words.</exception>
    Task<GameInstallation> Add(GameFolderCandidate candidate, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether <paramref name="installation"/> comes from a folder added with <see cref="Add"/>.
    /// </summary>
    bool IsAddedFolder(GameInstallation installation);

    /// <summary>
    /// The folders added so far.
    /// </summary>
    IReadOnlyList<AddedGameFolder> GetAddedFolders();

    /// <summary>
    /// Forgets a folder added with <see cref="Add"/>. Nothing on disk is touched. Returns false if the folder
    /// wasn't an added one.
    /// </summary>
    /// <exception cref="GameFolderException">The game in the folder is still managed by the app.</exception>
    Task<bool> Forget(AbsolutePath folder, CancellationToken cancellationToken = default);
}

/// <summary>
/// What <see cref="IGameFolderService.Check"/> found.
/// </summary>
/// <param name="Folder">The folder that was checked.</param>
/// <param name="Exists">Whether it is a folder.</param>
/// <param name="Candidates">The games found in or near it.</param>
[PublicAPI]
public record GameFolderCheck(AbsolutePath Folder, bool Exists, IReadOnlyList<GameFolderCandidate> Candidates);

/// <summary>
/// A game found by <see cref="IGameFolderService.Check"/>.
/// </summary>
/// <param name="Game">The game.</param>
/// <param name="Path">The game's top folder. Not always the folder that was checked.</param>
/// <param name="IsCheckedFolder">Whether <paramref name="Path"/> is the folder that was checked.</param>
/// <param name="Store">
/// The store that installed the copy, or <see cref="GameStore.ManuallyAdded"/> when the folder doesn't say.
/// </param>
/// <param name="Existing">The installation the app already has for this folder, if any.</param>
/// <param name="Conflict">
/// An installation of the same game from the same store in another folder, if any. The app keeps one copy of a game
/// per store, so this candidate can't be added.
/// </param>
[PublicAPI]
public record GameFolderCandidate(
    IGameData Game,
    AbsolutePath Path,
    bool IsCheckedFolder,
    GameStore Store,
    GameInstallation? Existing,
    GameInstallation? Conflict)
{
    /// <summary>
    /// Whether <see cref="IGameFolderService.Add"/> would accept this candidate.
    /// </summary>
    public bool CanAdd => Existing is null && Conflict is null;
}

/// <summary>
/// A folder added with <see cref="IGameFolderService.Add"/>.
/// </summary>
/// <param name="Game">The game, or null when this build of the app no longer supports it.</param>
/// <param name="Path">The stored folder.</param>
/// <param name="Installation">The installation located there, or null when the folder is missing or hidden by another copy.</param>
[PublicAPI]
public record AddedGameFolder(IGameData? Game, AbsolutePath Path, GameInstallation? Installation);

/// <summary>
/// A game folder can't be added or forgotten. The message is written for the user.
/// </summary>
[PublicAPI]
public class GameFolderException(string message) : Exception(message);
