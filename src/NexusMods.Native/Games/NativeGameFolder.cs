using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.Games;

/// <summary>
/// What a game looks like on disk, for <see cref="NativeGameFolder.Inspect"/>.
/// </summary>
/// <param name="Id">The caller's name for the game; returned unchanged in <see cref="GameFolderMatch.Id"/>.</param>
/// <param name="PrimaryFile">The game's main file, relative to its top folder, with <c>/</c> separators.</param>
/// <param name="SteamAppIds">Steam app ids of the game.</param>
/// <param name="GogProductIds">GOG product ids of the game.</param>
[PublicAPI]
public record GameFolderSignature(string Id, string PrimaryFile, IReadOnlyList<uint> SteamAppIds, IReadOnlyList<ulong> GogProductIds);

/// <summary>
/// The kind of executable a game's main file is.
/// </summary>
[PublicAPI]
public enum GameFolderPlatform
{
    /// <summary>Neither a Windows nor a Linux executable.</summary>
    Unknown,
    /// <summary>A Windows executable.</summary>
    Windows,
    /// <summary>A Linux executable.</summary>
    Linux,
}

/// <summary>
/// A game folder inside a Steam library.
/// </summary>
/// <param name="AppId">The Steam app id.</param>
/// <param name="BuildId">The installed build, if the app manifest names it.</param>
/// <param name="ManifestIds">Manifest id of every installed depot.</param>
/// <param name="LastOwner">Steam id of the account that installed the game, or 0.</param>
/// <param name="Steamapps">The library's <c>steamapps</c> folder.</param>
/// <param name="WinePrefix">The Proton prefix of the game, when it exists.</param>
[PublicAPI]
public record GameFolderSteamInstall(uint AppId, string? BuildId, IReadOnlyList<string> ManifestIds, ulong LastOwner, string Steamapps, string? WinePrefix);

/// <summary>
/// A game folder installed by GOG.
/// </summary>
/// <param name="ProductId">The GOG product id.</param>
/// <param name="BuildId">The installed build, if known.</param>
/// <param name="DlcProductIds">Product ids of installed DLCs.</param>
[PublicAPI]
public record GameFolderGogInstall(ulong ProductId, string? BuildId, IReadOnlyList<ulong> DlcProductIds);

/// <summary>
/// A game found in or near an inspected folder.
/// </summary>
/// <param name="Id">The <see cref="GameFolderSignature.Id"/> of the game.</param>
/// <param name="Root">The game's top folder.</param>
/// <param name="Exact">Whether <paramref name="Root"/> is the inspected folder itself.</param>
/// <param name="Platform">What the game's main file is built for.</param>
/// <param name="Steam">Set when the folder is in a Steam library and Steam's app manifest names it.</param>
/// <param name="Gog">Set when the folder holds GOG's install information.</param>
[PublicAPI]
public record GameFolderMatch(string Id, string Root, bool Exact, GameFolderPlatform Platform, GameFolderSteamInstall? Steam, GameFolderGogInstall? Gog);

/// <summary>
/// Result of <see cref="NativeGameFolder.Inspect"/>.
/// </summary>
/// <param name="Exists">Whether the inspected path is a folder.</param>
/// <param name="Matches">The games found, at most one entry per game.</param>
[PublicAPI]
public record GameFolderInspection(bool Exists, IReadOnlyList<GameFolderMatch> Matches);

/// <summary>
/// Checks a folder the user points the app at, done by the Rust library
/// (<c>native/lilypad_core/src/game_folder.rs</c>): which games it holds, and which store installed them.
/// </summary>
[PublicAPI]
public static class NativeGameFolder
{
    /// <summary>
    /// Looks for <paramref name="games"/> in <paramref name="path"/> (a full path). With
    /// <paramref name="searchNearby"/>, the folders above it and directly inside it are tried too. Blocking, but
    /// quick: it reads a handful of small files.
    /// </summary>
    /// <exception cref="NativeCallException">The path is not a full path, or a signature is invalid.</exception>
    public static GameFolderInspection Inspect(string path, IReadOnlyList<GameFolderSignature> games, bool searchNearby)
    {
        var request = JsonSerializer.SerializeToUtf8Bytes(new InspectRequest(path, games, searchNearby), SetupFingerprint.JsonOptions);
        var json = LilypadCore.GameFolderInspect(request);
        var result = JsonSerializer.Deserialize<NativeInspection>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");

        var matches = result.Matches
            .Select(m => new GameFolderMatch(m.Id, m.Root, m.Exact, ParsePlatform(m.Platform), m.Steam, m.Gog))
            .ToArray();
        return new GameFolderInspection(result.Exists, matches);
    }

    private static GameFolderPlatform ParsePlatform(string value) => value switch
    {
        "windows" => GameFolderPlatform.Windows,
        "linux" => GameFolderPlatform.Linux,
        _ => GameFolderPlatform.Unknown,
    };

    private record InspectRequest(string Path, IReadOnlyList<GameFolderSignature> Games, bool SearchNearby);

    private record NativeMatch(string Id, string Root, bool Exact, string Platform, GameFolderSteamInstall? Steam, GameFolderGogInstall? Gog);

    private record NativeInspection(bool Exists, List<NativeMatch> Matches);
}
