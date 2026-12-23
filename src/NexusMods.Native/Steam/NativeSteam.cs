using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.Steam;

/// <summary>
/// A depot of a Steam game, as installed.
/// </summary>
/// <param name="DlcAppId">The DLC the depot belongs to (<c>dlcappid</c>), or <c>null</c> for a depot of the game
/// itself. Steam hands out a DLC depot's manifests and keys under the DLC's app id.</param>
[PublicAPI]
public record SteamInstalledDepot(uint DepotId, ulong ManifestId, ulong Size, uint? DlcAppId = null);

/// <summary>
/// A game installed with Steam.
/// </summary>
/// <param name="AppId">Steam app id.</param>
/// <param name="Name">Name from the app manifest.</param>
/// <param name="Path">The game folder.</param>
/// <param name="Library">The Steam library folder it is in.</param>
/// <param name="ManifestPath">Its <c>appmanifest_&lt;appid&gt;.acf</c>.</param>
/// <param name="StateFlags">Steam's install state flags (4 means fully installed).</param>
/// <param name="LastOwner">SteamID64 of the account that last owned it, or 0.</param>
/// <param name="InstalledDepots">Installed depots and their manifest ids.</param>
/// <param name="ProtonPrefix">The Wine prefix Proton made for it, if there is one.</param>
[PublicAPI]
public record SteamGameInfo(
    uint AppId,
    string Name,
    string Path,
    string Library,
    string ManifestPath,
    uint StateFlags,
    ulong LastOwner,
    IReadOnlyList<SteamInstalledDepot> InstalledDepots,
    string? ProtonPrefix);

/// <summary>
/// What Steam installed in a game folder, from the library's <c>appmanifest_&lt;appid&gt;.acf</c>.
/// </summary>
/// <param name="AppId">Steam app id.</param>
/// <param name="InstalledDepots">Every installed depot with the manifest Steam put on disk.</param>
/// <param name="Branch">The branch the files come from; <c>public</c> unless a beta is installed.</param>
[PublicAPI]
public record SteamInstalledApp(uint AppId, IReadOnlyList<SteamInstalledDepot> InstalledDepots, string Branch);

/// <summary>
/// Result of <see cref="NativeSteam.Find"/>.
/// </summary>
/// <param name="SteamPath">The Steam installation used, or <c>null</c> when Steam wasn't found.</param>
/// <param name="Libraries">Every library folder, the Steam folder included.</param>
/// <param name="Games">Every game found.</param>
/// <param name="Errors">Libraries or manifests that couldn't be read. They never stop the search.</param>
[PublicAPI]
public record SteamFindResult(string? SteamPath, IReadOnlyList<string> Libraries, IReadOnlyList<SteamGameInfo> Games, IReadOnlyList<string> Errors);

/// <summary>
/// Steam library detection by the Rust library (<c>native/lilypad_core/src/steam.rs</c>): reads
/// <c>libraryfolders.vdf</c>, every <c>appmanifest_*.acf</c> and <c>localconfig.vdf</c>.
/// </summary>
[PublicAPI]
public static class NativeSteam
{
    /// <summary>
    /// Finds Steam in the first valid folder of <paramref name="roots"/>, and the games in its libraries.
    /// </summary>
    /// <param name="roots">Candidate Steam installation folders, most preferred first.</param>
    /// <param name="appIds">Only report these games; empty for all.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="NativeCallException">The native call failed.</exception>
    public static SteamFindResult Find(IEnumerable<string> roots, IEnumerable<uint>? appIds = null, CancellationToken cancellationToken = default)
    {
        var request = new FindRequest(roots.ToArray(), appIds?.ToArray() ?? []);
        var json = LilypadCore.SteamFind(JsonSerializer.SerializeToUtf8Bytes(request, SetupFingerprint.JsonOptions), cancellationToken);
        return JsonSerializer.Deserialize<SteamFindResult>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");
    }

    /// <summary>
    /// A game's launch options for the account <paramref name="owner"/> (a SteamID64), or <c>null</c> if it has none.
    /// </summary>
    /// <exception cref="NativeCallException">The account's config file is missing or damaged, or the native call failed.</exception>
    public static string? LaunchOptions(string steamPath, ulong owner, uint appId, CancellationToken cancellationToken = default)
    {
        var request = new LaunchOptionsRequest(steamPath, owner, appId);
        var json = LilypadCore.SteamLaunchOptions(JsonSerializer.SerializeToUtf8Bytes(request, SetupFingerprint.JsonOptions), cancellationToken);
        return JsonSerializer.Deserialize<LaunchOptionsResult>(json, SetupFingerprint.JsonOptions)?.LaunchOptions;
    }

    private record FindRequest(IReadOnlyList<string> Roots, IReadOnlyList<uint> AppIds);

    /// <summary>
    /// Reads what Steam installed in <paramref name="gameFolder"/> (<c>&lt;library&gt;/steamapps/common/&lt;installdir&gt;</c>).
    /// </summary>
    /// <exception cref="NativeCallException">The folder isn't in a Steam library, or the library has no readable app
    /// manifest of <paramref name="appId"/> for it.</exception>
    public static SteamInstalledApp InstalledApp(string gameFolder, uint appId, CancellationToken cancellationToken = default)
    {
        var request = new InstalledAppRequest(gameFolder, appId);
        var json = LilypadCore.SteamInstalledApp(JsonSerializer.SerializeToUtf8Bytes(request, SetupFingerprint.JsonOptions), cancellationToken);
        return JsonSerializer.Deserialize<SteamInstalledApp>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");
    }

    private record InstalledAppRequest(string GameFolder, uint AppId);

    private record LaunchOptionsRequest(string SteamPath, ulong Owner, uint AppId);

    private record LaunchOptionsResult(string? LaunchOptions);
}
