using JetBrains.Annotations;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.Attributes;
using NexusMods.MnemonicDB.Abstractions.Models;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Hashes;

namespace NexusMods.Abstractions.Loadouts;

/// <summary>
/// A file the user confirmed is part of the original game install.
/// </summary>
/// <remarks>
/// The known-versions file hash database is no longer updated, so a store patch released after it was built
/// has files the app cannot recognise. When the user confirms that a game folder is a fresh install, its
/// unrecognised files are recorded here and treated like game files from the hash database: they are not
/// External Changes, and resetting the folder to its original state keeps them.
/// Files from the hash database win over these for the same path.
/// </remarks>
[PublicAPI]
public partial class LocalGameFile : IModelDefinition
{
    private const string Namespace = "NexusMods.Loadouts.LocalGameFile";

    /// <summary>
    /// The path of the file, with the owning game installation as the parent.
    /// </summary>
    public static readonly GamePathParentAttribute Path = new(Namespace, nameof(Path));

    /// <summary>
    /// The hash of the file when the user confirmed it.
    /// </summary>
    public static readonly HashAttribute Hash = new(Namespace, nameof(Hash));

    /// <summary>
    /// The size of the file (in bytes).
    /// </summary>
    public static readonly SizeAttribute Size = new(Namespace, nameof(Size));

    /// <summary>
    /// The SHA-1 the game store lists for this file, when the store confirmed it rather than the user.
    /// Lets a later check skip reading files whose content hasn't changed.
    /// </summary>
    public static readonly Sha1Attribute StoreSha1 = new(Namespace, nameof(StoreSha1)) { IsOptional = true };

    /// <summary>
    /// The MD5 the game store lists for this file (GOG), when the store confirmed it rather than the user.
    /// Lets a later check skip reading files whose content hasn't changed.
    /// </summary>
    public static readonly Md5Attribute StoreMd5 = new(Namespace, nameof(StoreMd5)) { IsOptional = true };

    /// <summary>
    /// The owning game installation.
    /// </summary>
    public static readonly ReferenceAttribute<Sdk.Games.GameInstallMetadata> Game = new(Namespace, nameof(Game));

    /// <summary>
    /// Whether the game store confirmed this file (rather than the user).
    /// </summary>
    public static bool IsStoreConfirmed(ReadOnly file) => file.Contains(StoreSha1) || file.Contains(StoreMd5);
}
