namespace NexusMods.Abstractions.Loadouts.Synchronizers.Rules;

/// <summary>
/// What the synchronizer knows about a file: which sources have it, which hashes are equal, and so on. Computed by the
/// Rust library (<c>native/lilypad_core/src/sync_plan.rs</c>), which uses the same bit values.
/// </summary>
[Flags]
public enum Signature : ushort
{
    /// <summary>
    /// Empty signature, used only as a way to detect an uninitialized signature.
    /// </summary>
    Empty = 0,
    
    /// <summary>
    /// True if the file exists on disk.
    /// </summary>
    DiskExists = 1 << 0,
    
    /// <summary>
    /// True if the file exists in the previous state.
    /// </summary>
    PrevExists = 1 << 1,
    
    /// <summary>
    /// True if the file exists in the loadout.
    /// </summary>
    LoadoutExists = 1 << 2,
    
    /// <summary>
    /// True if the hashes of the disk and previous state are equal.
    /// </summary>
    DiskEqualsPrev = 1 << 3,
    
    /// <summary>
    /// True if the hashes of the previous state and loadout are equal.
    /// </summary>
    PrevEqualsLoadout = 1 << 4,
    
    /// <summary>
    /// True if the hashes of the disk and loadout are equal.
    /// </summary>
    DiskEqualsLoadout = 1 << 5,
    
    /// <summary>
    /// True if the file on disk is already archived.
    /// </summary>
    DiskArchived = 1 << 6,
    
    /// <summary>
    /// True if the file in the previous state is archived.
    /// </summary>
    PrevArchived = 1 << 7,
    
    /// <summary>
    /// True if the file in the loadout is archived.
    /// </summary>
    LoadoutArchived = 1 << 8,
    
    /// <summary>
    /// True if the path is ignored, i.e. it is on a game-specific ignore list.
    /// </summary>
    PathIsIgnored = 1 << 9,
    
    /// <summary>
    /// True if the item is a game file
    /// </summary>
    IsGameFile = 1 << 10,
    
    /// <summary>
    /// True if the item is an intrinsic file, i.e. not from a mod or the game files
    /// </summary>
    IsIntrinsicFile = 1 << 11,
}
