namespace NexusMods.Abstractions.Games;

/// <summary>
/// A game that knows which files in its folder change on their own (logs, caches, per-machine settings), so the
/// same-setup fingerprint leaves them out and two machines with the same mods still match.
/// </summary>
public interface IHaveSetupFingerprintExcludes
{
    /// <summary>
    /// Glob patterns, matched case-insensitively against <c>Game/&lt;path relative to the game folder&gt;</c>.
    /// <c>*</c> does not cross <c>/</c>; <c>**</c> does.
    /// </summary>
    IReadOnlyList<string> SetupFingerprintExcludes { get; }
}
