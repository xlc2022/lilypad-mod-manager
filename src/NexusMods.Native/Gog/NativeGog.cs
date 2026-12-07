using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.Gog;

/// <summary>
/// Who is signed in to GOG.
/// </summary>
[PublicAPI]
public record GogAccountStatus(bool SignedIn, string? UserName, ulong UserId);

/// <summary>
/// A usable GOG access token, or why there is none.
/// </summary>
/// <param name="AccessToken">The token, or <c>null</c> when nobody is signed in.</param>
/// <param name="Rejected">GOG refused the saved sign-in; it was forgotten.</param>
[PublicAPI]
public record GogAccessToken(string? AccessToken, bool Rejected)
{
    /// <inheritdoc />
    public override string ToString() => $"{nameof(GogAccessToken)} {{ HasToken = {AccessToken is not null}, {nameof(Rejected)} = {Rejected} }}";
}

/// <summary>
/// A file GOG ships in a build.
/// </summary>
/// <param name="Path">Relative to the game folder, with <c>/</c> separators.</param>
/// <param name="Variants">The contents the file may have; depots of different languages can differ.</param>
[PublicAPI]
public record GogFile(string Path, IReadOnlyList<GogFileVariant> Variants);

/// <summary>
/// One possible content of a GOG file.
/// </summary>
/// <param name="Size">Size in bytes.</param>
/// <param name="Md5">MD5, lowercase hex.</param>
[PublicAPI]
public record GogFileVariant(ulong Size, string Md5);

/// <summary>
/// The files of a GOG build.
/// </summary>
/// <param name="NeedsSignIn">GOG wants a sign-in to list this build.</param>
/// <param name="SignInRejected">The saved sign-in was refused and forgotten.</param>
/// <param name="Os"><c>windows</c> or <c>linux</c>.</param>
/// <param name="VersionName">GOG's name of the version.</param>
/// <param name="Files">The files.</param>
[PublicAPI]
public record GogFileList(bool NeedsSignIn, bool SignInRejected, string? Os, string? VersionName, IReadOnlyList<GogFile> Files);

/// <summary>
/// GOG sign-in and file lists, done by the Rust library (<c>native/lilypad_core/src/gog_account.rs</c>,
/// <c>gog_files.rs</c>). Calls that talk to GOG block: run them on a worker thread.
/// </summary>
[PublicAPI]
public static class NativeGog
{
    /// <summary>
    /// The GOG page to open in the browser to sign in. GOG sends the browser to <c>nxm://gog-auth?code=...</c> after.
    /// </summary>
    public static Uri LoginUrl()
        => new(Deserialize<LoginUrlResult>(LilypadCore.GogLoginUrl("{}"u8)).Url);

    /// <summary>
    /// Finishes a sign-in with the code from GOG's page and saves it in <paramref name="folder"/>.
    /// </summary>
    /// <exception cref="NativeCallException">GOG refused the code or couldn't be reached.</exception>
    public static GogAccountStatus SignIn(string folder, string code, CancellationToken cancellationToken = default)
        => Deserialize<GogAccountStatus>(LilypadCore.GogSignIn(Json(new SignInRequest(folder, code)), cancellationToken));

    /// <summary>
    /// Who is signed in. A missing or damaged file counts as signed out.
    /// </summary>
    public static GogAccountStatus Status(string folder)
        => Deserialize<GogAccountStatus>(LilypadCore.GogAccountStatus(Json(new AccountRequest(folder))));

    /// <summary>
    /// Forgets the saved sign-in.
    /// </summary>
    public static GogAccountStatus SignOut(string folder)
        => Deserialize<GogAccountStatus>(LilypadCore.GogSignOut(Json(new AccountRequest(folder))));

    /// <summary>
    /// A usable access token, refreshed first when it ran out.
    /// </summary>
    /// <exception cref="NativeCallException">GOG couldn't be reached.</exception>
    public static GogAccessToken AccessToken(string folder, CancellationToken cancellationToken = default)
        => Deserialize<GogAccessToken>(LilypadCore.GogAccessToken(Json(new AccountRequest(folder)), cancellationToken));

    /// <summary>
    /// The files of build <paramref name="buildId"/> of product <paramref name="productId"/> and its installed DLCs.
    /// Uses the saved sign-in in <paramref name="folder"/> only when GOG asks for one.
    /// </summary>
    /// <exception cref="NativeCallException">GOG doesn't list the build, or couldn't be reached.</exception>
    public static GogFileList FileList(string folder, ulong productId, ulong buildId, IEnumerable<ulong> dlcProductIds, CancellationToken cancellationToken = default)
        => Deserialize<GogFileList>(LilypadCore.GogFileList(Json(new ListRequest(folder, productId, buildId, dlcProductIds.ToArray())), cancellationToken));

    private static byte[] Json<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, SetupFingerprint.JsonOptions);

    private static T Deserialize<T>(byte[] json) => JsonSerializer.Deserialize<T>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");

    private record LoginUrlResult(string Url);

    private record AccountRequest(string Folder);

    private record SignInRequest(string Folder, string Code);

    private record ListRequest(string Folder, ulong ProductId, ulong BuildId, IReadOnlyList<ulong> DlcProductIds);
}
