using JetBrains.Annotations;
using NexusMods.Sdk.Games;

namespace NexusMods.Abstractions.Loadouts.Synchronizers;

/// <summary>
/// Asks the game store which files belong to the installed version of a game, and records the files in the
/// game folder that match as original game files (<see cref="LocalGameFile"/>).
/// </summary>
/// <remarks>
/// This replaces the frozen file hash database for store versions released after it was built.
/// </remarks>
[PublicAPI]
public interface IStoreGameFileVerifier
{
    /// <summary>
    /// Whether the store of this installation can be asked.
    /// </summary>
    bool Supports(GameInstallation installation);

    /// <summary>
    /// Whether the user is already signed in to the store, so a check needs nothing from them.
    /// </summary>
    ValueTask<bool> IsSignedIn();

    /// <summary>
    /// Gets the store's file list for the installed version, compares it with the game folder and replaces the
    /// recorded original game files of this installation with the files that match. Signs in to the store first
    /// if needed, which may need the user.
    /// </summary>
    /// <param name="installation">The game installation.</param>
    /// <param name="locatorIds">The installed version, when the store changed it after the installation was located.</param>
    /// <param name="cancellationToken">Cancels the check, including a pending sign-in.</param>
    Task<StoreGameFileVerification> VerifyAndRecord(GameInstallation installation, LocatorId[]? locatorIds = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// The outcome of <see cref="IStoreGameFileVerifier.VerifyAndRecord"/>.
/// </summary>
/// <param name="StoreFiles">How many files the store lists for the installed version.</param>
/// <param name="MatchingFiles">How many of them are in the game folder with the content the store lists.</param>
/// <param name="DifferentFiles">How many of them are in the game folder with other content, such as a mod's.</param>
[PublicAPI]
public record StoreGameFileVerification(int StoreFiles, int MatchingFiles, int DifferentFiles);

/// <summary>
/// Thrown by <see cref="IStoreGameFileVerifier.VerifyAndRecord"/> when the store wants a sign-in before it lists
/// the files of the installed version, and the verifier can't sign in by itself.
/// </summary>
[PublicAPI]
public class StoreSignInRequiredException(string message) : Exception(message);
