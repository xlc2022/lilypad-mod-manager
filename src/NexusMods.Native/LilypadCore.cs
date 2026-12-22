using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.FileStore;

namespace NexusMods.Native;

/// <summary>
/// Progress of a native job.
/// </summary>
[PublicAPI]
public readonly record struct NativeProgress(ulong FilesDone, ulong FilesTotal, ulong BytesDone, ulong BytesTotal);

/// <summary>
/// Safe wrappers around the functions of the Rust library (<c>native/lilypad_core</c>).
/// </summary>
/// <remarks>
/// Calls are blocking; run them on a worker thread. Results and requests are JSON (UTF-8 bytes).
/// </remarks>
[PublicAPI]
public static unsafe class LilypadCore
{
    private const int Ok = 0;
    private const int Error = 1;
    private const int Cancelled = 2;
    private const int Panic = 3;
    private const int StoreMissing = 5;

    /// <summary>
    /// Version of the loaded native library.
    /// </summary>
    public static string Version => Marshal.PtrToStringUTF8((nint)NativeMethods.lp_version()) ?? "";

    /// <summary>
    /// xxHash3-64 (seed 0) of <paramref name="data"/>, computed by the native library.
    /// </summary>
    public static ulong XxHash3(ReadOnlySpan<byte> data)
    {
        fixed (byte* ptr = data)
        {
            return NativeMethods.lp_xxh3_64(ptr, (nuint)data.Length);
        }
    }

    /// <summary>
    /// The key two UTF-8 paths match by, which ignores case like <c>GamePath</c>. See <c>sync_plan::path_key</c> in the
    /// Rust code.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="buffer">Holds the result; replaced by a larger one if needed.</param>
    public static ReadOnlySpan<byte> PathKey(ReadOnlySpan<byte> path, scoped ref byte[] buffer)
    {
        while (true)
        {
            nuint length;
            fixed (byte* input = path)
            fixed (byte* output = buffer)
            {
                length = NativeMethods.lp_path_key(input, (nuint)path.Length, output, (nuint)buffer.Length);
            }

            if (length <= (nuint)buffer.Length) return buffer.AsSpan(0, (int)length);
            buffer = new byte[length];
        }
    }

    /// <summary>
    /// Scans folders and returns their manifest as JSON. See <c>fingerprint::ScanRequest</c> and
    /// <c>fingerprint::Manifest</c> in the Rust code.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="NativeCallException">The scan failed.</exception>
    public static byte[] FingerprintScan(ReadOnlySpan<byte> requestJson, Action<NativeProgress>? progress, CancellationToken cancellationToken)
        => Invoke(requestJson, progress, cancellationToken, &NativeMethods.lp_fingerprint_scan);

    /// <summary>
    /// Lists every file in some folders with size and modification time, as JSON. See <c>index::ListRequest</c> and
    /// <c>index::Listing</c> in the Rust code.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="NativeCallException">The listing failed.</exception>
    public static byte[] IndexList(ReadOnlySpan<byte> requestJson, CancellationToken cancellationToken)
        => Invoke(requestJson, null, cancellationToken, &IndexListAdapter);

    /// <summary>
    /// Spells file paths the way the disk does, as JSON. See <c>disk_case::SpellRequest</c> and
    /// <c>disk_case::SpellResult</c> in the Rust code.
    /// </summary>
    /// <exception cref="NativeCallException">A folder couldn't be read.</exception>
    public static byte[] DiskSpellPaths(ReadOnlySpan<byte> requestJson)
        => Invoke(requestJson, null, CancellationToken.None, &NativeMethods.lp_disk_spell_paths);

    /// <summary>
    /// Hashes many files at once, as JSON. See <c>index::HashRequest</c> and <c>index::HashResults</c> in the Rust code.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="NativeCallException">The request was invalid.</exception>
    public static byte[] HashFiles(ReadOnlySpan<byte> requestJson, Action<NativeProgress>? progress, CancellationToken cancellationToken)
        => Invoke(requestJson, progress, cancellationToken, &NativeMethods.lp_hash_files);

    /// <summary>
    /// Finds Steam and its games. See <c>steam::FindRequest</c> and <c>steam::FindResult</c>.
    /// </summary>
    public static byte[] SteamFind(ReadOnlySpan<byte> requestJson, CancellationToken cancellationToken)
        => Invoke(requestJson, null, cancellationToken, &NativeMethods.lp_steam_find);

    /// <summary>
    /// Reads a game's Steam launch options. See <c>steam::LaunchOptionsRequest</c>.
    /// </summary>
    public static byte[] SteamLaunchOptions(ReadOnlySpan<byte> requestJson, CancellationToken cancellationToken)
        => Invoke(requestJson, null, cancellationToken, &NativeMethods.lp_steam_launch_options);

    /// <summary>
    /// Reads what Steam installed in a game folder. See <c>steam::InstalledAppRequest</c> and <c>steam::InstalledApp</c>.
    /// </summary>
    public static byte[] SteamInstalledApp(ReadOnlySpan<byte> requestJson, CancellationToken cancellationToken)
        => Invoke(requestJson, null, cancellationToken, &NativeMethods.lp_steam_installed_app);

    /// <summary>
    /// Writes a <c>.lpd</c> setup file. See <c>package::WriteRequest</c> and <c>package::WriteResult</c>.
    /// </summary>
    public static byte[] PackageWrite(ReadOnlySpan<byte> requestJson, Action<NativeProgress>? progress, CancellationToken cancellationToken)
        => Invoke(requestJson, progress, cancellationToken, &NativeMethods.lp_package_write);

    /// <summary>
    /// Reads a <c>.lpd</c> setup file's manifest and contents list. See <c>package::PackageContents</c>.
    /// </summary>
    public static byte[] PackageRead(ReadOnlySpan<byte> requestJson, CancellationToken cancellationToken)
        => Invoke(requestJson, null, cancellationToken, &NativeMethods.lp_package_read);

    /// <summary>
    /// Extracts stored files from a <c>.lpd</c> setup file. See <c>package::ExtractRequest</c>.
    /// </summary>
    public static byte[] PackageExtract(ReadOnlySpan<byte> requestJson, Action<NativeProgress>? progress, CancellationToken cancellationToken)
        => Invoke(requestJson, progress, cancellationToken, &NativeMethods.lp_package_extract);

    /// <summary>
    /// Checks which games a folder holds and which store installed them. See <c>game_folder::InspectRequest</c> and
    /// <c>game_folder::Inspection</c> in the Rust code.
    /// </summary>
    /// <exception cref="NativeCallException">The request was invalid.</exception>
    public static byte[] GameFolderInspect(ReadOnlySpan<byte> requestJson)
        => Invoke(requestJson, null, CancellationToken.None, &NativeMethods.lp_game_folder_inspect);

    /// <summary>
    /// Reads the product patch number from the installed Cyberpunk executable without running it.
    /// </summary>
    public static string ReadCyberpunkVersion(string executablePath)
    {
        var result = Invoke(JsonSerializer.SerializeToUtf8Bytes(executablePath), null, CancellationToken.None, &NativeMethods.lp_cyberpunk_version);
        return JsonSerializer.Deserialize<string>(result) ?? throw new NativeCallException("Missing Cyberpunk version");
    }

    /// <summary>
    /// Matches the Nexus Mods collections of a setup file with the revisions on this machine. See
    /// <c>collection_link::PlanRequest</c> and <c>collection_link::PlanResult</c>.
    /// </summary>
    public static byte[] CollectionLinkPlan(ReadOnlySpan<byte> requestJson)
        => Invoke(requestJson, null, CancellationToken.None, &NativeMethods.lp_collection_link_plan);

    /// <summary>
    /// Decides where the files of a Cyberpunk 2077 mod archive go. See <c>cyberpunk_layout::PlanRequest</c> and
    /// <c>cyberpunk_layout::PlanResult</c>.
    /// </summary>
    public static byte[] CyberpunkLayoutPlan(ReadOnlySpan<byte> requestJson)
        => Invoke(requestJson, null, CancellationToken.None, &NativeMethods.lp_cyberpunk_layout_plan);

    /// <summary>
    /// The text of Cyberpunk 2077's archive load order file. See <c>cyberpunk_layout::modlist</c>.
    /// </summary>
    public static byte[] CyberpunkArchiveModList(ReadOnlySpan<byte> requestJson)
        => Invoke(requestJson, null, CancellationToken.None, &NativeMethods.lp_cyberpunk_archive_modlist);

    /// <summary>
    /// Plans the import of a setup file. See <c>import::PlanRequest</c> and <c>import::Plan</c>.
    /// </summary>
    public static byte[] ImportPlan(ReadOnlySpan<byte> requestJson, CancellationToken cancellationToken)
        => Invoke(requestJson, null, cancellationToken, &NativeMethods.lp_import_plan);

    /// <summary>
    /// Decides the loadout synchronizer's actions for every file. See <c>sync_plan::PlanRequest</c> and
    /// <c>sync_plan::Plan</c>.
    /// </summary>
    public static byte[] SyncPlan(ReadOnlySpan<byte> requestJson)
        => Invoke(requestJson, null, CancellationToken.None, &NativeMethods.lp_sync_plan);

    /// <summary>
    /// Checks a setup file's format version. See <c>import::VersionRequest</c>.
    /// </summary>
    public static byte[] ImportCheckVersion(ReadOnlySpan<byte> requestJson)
        => Invoke(requestJson, null, CancellationToken.None, &NativeMethods.lp_import_check_version);

    /// <summary>
    /// Says who is signed in to Steam. See <c>steam_account::AccountRequest</c> and <c>steam_account::AccountStatus</c>.
    /// </summary>
    public static byte[] SteamAccountStatus(ReadOnlySpan<byte> requestJson)
        => InvokeSimple(requestJson, &NativeMethods.lp_steam_account_status);

    /// <summary>
    /// The saved Steam account name and token. See <c>steam_account::Credentials</c>.
    /// </summary>
    public static byte[] SteamAccountCredentials(ReadOnlySpan<byte> requestJson)
        => InvokeSimple(requestJson, &NativeMethods.lp_steam_account_credentials);

    /// <summary>
    /// Saves a Steam sign-in. See <c>steam_account::SaveRequest</c>.
    /// </summary>
    public static byte[] SteamAccountSave(ReadOnlySpan<byte> requestJson)
        => InvokeSimple(requestJson, &NativeMethods.lp_steam_account_save);

    /// <summary>
    /// Forgets the saved Steam sign-in. See <c>steam_account::AccountRequest</c>.
    /// </summary>
    public static byte[] SteamAccountSignOut(ReadOnlySpan<byte> requestJson)
        => InvokeSimple(requestJson, &NativeMethods.lp_steam_account_sign_out);

    /// <summary>
    /// The GOG sign-in page. See <c>gog_account::LoginUrl</c>.
    /// </summary>
    public static byte[] GogLoginUrl(ReadOnlySpan<byte> requestJson)
        => InvokeSimple(requestJson, &NativeMethods.lp_gog_login_url);

    /// <summary>
    /// Finishes a GOG sign-in (talks to GOG). See <c>gog_account::SignInRequest</c>.
    /// </summary>
    public static byte[] GogSignIn(ReadOnlySpan<byte> requestJson, CancellationToken cancellationToken)
        => Invoke(requestJson, null, cancellationToken, &GogSignInAdapter);

    /// <summary>
    /// Says who is signed in to GOG. See <c>gog_account::AccountStatus</c>.
    /// </summary>
    public static byte[] GogAccountStatus(ReadOnlySpan<byte> requestJson)
        => InvokeSimple(requestJson, &NativeMethods.lp_gog_account_status);

    /// <summary>
    /// Forgets the saved GOG sign-in. See <c>gog_account::AccountRequest</c>.
    /// </summary>
    public static byte[] GogSignOut(ReadOnlySpan<byte> requestJson)
        => InvokeSimple(requestJson, &NativeMethods.lp_gog_sign_out);

    /// <summary>
    /// A usable GOG access token (may talk to GOG). See <c>gog_account::AccessToken</c>.
    /// </summary>
    public static byte[] GogAccessToken(ReadOnlySpan<byte> requestJson, CancellationToken cancellationToken)
        => Invoke(requestJson, null, cancellationToken, &GogAccessTokenAdapter);

    /// <summary>
    /// Lists the files of a GOG build (talks to GOG). See <c>gog_files::ListRequest</c> and <c>gog_files::FileList</c>.
    /// </summary>
    public static byte[] GogFileList(ReadOnlySpan<byte> requestJson, CancellationToken cancellationToken)
        => Invoke(requestJson, null, cancellationToken, &GogFileListAdapter);

    private static int GogSignInAdapter(
        byte* request, nuint requestLen, LpCancel* cancel,
        delegate* unmanaged[Cdecl]<void*, ulong, ulong, ulong, ulong, void> progress, void* context, LpBuffer* output)
        => NativeMethods.lp_gog_sign_in(request, requestLen, cancel, output);

    private static int GogAccessTokenAdapter(
        byte* request, nuint requestLen, LpCancel* cancel,
        delegate* unmanaged[Cdecl]<void*, ulong, ulong, ulong, ulong, void> progress, void* context, LpBuffer* output)
        => NativeMethods.lp_gog_access_token(request, requestLen, cancel, output);

    private static int GogFileListAdapter(
        byte* request, nuint requestLen, LpCancel* cancel,
        delegate* unmanaged[Cdecl]<void*, ulong, ulong, ulong, ulong, void> progress, void* context, LpBuffer* output)
        => NativeMethods.lp_gog_file_list(request, requestLen, cancel, output);

    /// <summary>
    /// Calls a native function that takes only a JSON request and returns JSON.
    /// </summary>
    private static byte[] InvokeSimple(ReadOnlySpan<byte> requestJson, delegate*<byte*, nuint, LpBuffer*, int> function)
    {
        int code;
        LpBuffer output;
        fixed (byte* request = requestJson)
        {
            code = function(request, (nuint)requestJson.Length, &output);
        }

        return TakeResult(code, output, CancellationToken.None);
    }

    private static int IndexListAdapter(
        byte* request, nuint requestLen, LpCancel* cancel,
        delegate* unmanaged[Cdecl]<void*, ulong, ulong, ulong, ulong, void> progress, void* context, LpBuffer* output)
        => NativeMethods.lp_index_list(request, requestLen, cancel, output);

    /// <summary>
    /// Calls a native function that takes a JSON request, a cancel token and a progress callback, and returns JSON.
    /// </summary>
    private static byte[] Invoke(
        ReadOnlySpan<byte> requestJson,
        Action<NativeProgress>? progress,
        CancellationToken cancellationToken,
        delegate*<byte*, nuint, LpCancel*, delegate* unmanaged[Cdecl]<void*, ulong, ulong, ulong, ulong, void>, void*, LpBuffer*, int> function)
    {
        fixed (byte* request = requestJson)
        {
            var pointer = request;
            var length = (nuint)requestJson.Length;
            return Run((cancel, onProgress, context, output) => function(pointer, length, cancel, onProgress, context, output), progress, cancellationToken, ToArray);
        }
    }

    /// <summary>
    /// A native call with a cancel token, a progress callback with its context, and an output buffer.
    /// </summary>
    internal delegate int CancellableCall(
        LpCancel* cancel,
        delegate* unmanaged[Cdecl]<void*, ulong, ulong, ulong, ulong, void> progress,
        void* context,
        LpBuffer* output);

    /// <summary>
    /// Reads the output of a successful call. The memory is freed afterwards.
    /// </summary>
    internal delegate T OutputReader<out T>(byte* output, nuint length);

    internal static byte[] ToArray(byte* output, nuint length) => new ReadOnlySpan<byte>(output, checked((int)length)).ToArray();

    /// <summary>
    /// Makes a native call that can be cancelled and reports progress.
    /// </summary>
    internal static T Run<T>(CancellableCall call, Action<NativeProgress>? progress, CancellationToken cancellationToken, OutputReader<T> read)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var cancel = NativeMethods.lp_cancel_new();
        var progressHandle = progress is null ? default : GCHandle.Alloc(progress);
        try
        {
            int code;
            LpBuffer output;
            using (cancellationToken.Register(static state => NativeMethods.lp_cancel_set((LpCancel*)(nint)state!), (nint)cancel))
            {
                code = call(
                    cancel,
                    progress is null ? null : &OnProgress,
                    progress is null ? null : (void*)GCHandle.ToIntPtr(progressHandle),
                    &output);
            }

            return TakeResult(code, output, cancellationToken, read);
        }
        finally
        {
            // The registration above is disposed first, so nothing can set the token after it is freed.
            NativeMethods.lp_cancel_free(cancel);
            if (progressHandle.IsAllocated) progressHandle.Free();
        }
    }

    /// <summary>
    /// Compares two manifests (JSON) and returns the differences as JSON. See <c>fingerprint::Comparison</c>.
    /// </summary>
    /// <exception cref="NativeCallException">A manifest could not be read.</exception>
    public static byte[] FingerprintCompare(ReadOnlySpan<byte> expectedJson, ReadOnlySpan<byte> actualJson)
    {
        LpBuffer output;
        int code;
        fixed (byte* expected = expectedJson)
        fixed (byte* actual = actualJson)
        {
            code = NativeMethods.lp_fingerprint_compare(expected, (nuint)expectedJson.Length, actual, (nuint)actualJson.Length, &output);
        }

        return TakeResult(code, output, CancellationToken.None);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnProgress(void* context, ulong filesDone, ulong filesTotal, ulong bytesDone, ulong bytesTotal)
    {
        // Called on native worker threads. An exception here would crash the process, so swallow it.
        try
        {
            var callback = (Action<NativeProgress>?)GCHandle.FromIntPtr((nint)context).Target;
            callback?.Invoke(new NativeProgress(filesDone, filesTotal, bytesDone, bytesTotal));
        }
        catch
        {
            // ignored: progress is informational
        }
    }

    private static byte[] TakeResult(int code, LpBuffer output, CancellationToken cancellationToken) => TakeResult(code, output, cancellationToken, ToArray);

    /// <summary>
    /// Reads and frees the output of a call, or throws its error.
    /// </summary>
    internal static T TakeResult<T>(int code, LpBuffer output, CancellationToken cancellationToken, OutputReader<T> read)
    {
        try
        {
            return code switch
            {
                Ok => read(output.ptr, output.len),
                Cancelled => throw new OperationCanceledException(cancellationToken),
                StoreMissing => throw new FileNotStoredException(BitConverter.ToUInt64(ToArray(output.ptr, output.len))),
                Error => throw new NativeCallException(Encoding.UTF8.GetString(ToArray(output.ptr, output.len))),
                Panic => throw new NativeCallException(Encoding.UTF8.GetString(ToArray(output.ptr, output.len))),
                _ => throw new NativeCallException($"native call returned unknown status {code}"),
            };
        }
        finally
        {
            NativeMethods.lp_buffer_free(output);
        }
    }
}
