using System.Text.Json;
using JetBrains.Annotations;
using NexusMods.Native.Fingerprint;

namespace NexusMods.Native.Games;

/// <summary>
/// One file of a mod archive and where it goes in the Cyberpunk 2077 game folder.
/// </summary>
/// <param name="Source">Path in the archive, with <c>/</c> separators.</param>
/// <param name="Destination">Path in the game folder, with <c>/</c> separators.</param>
[PublicAPI]
public record CyberpunkFileDestination(string Source, string Destination);

/// <summary>
/// The result of <see cref="NativeCyberpunkLayout.Plan"/>.
/// </summary>
[PublicAPI]
public abstract record CyberpunkLayoutPlan
{
    /// <summary>
    /// Where every file goes.
    /// </summary>
    /// <param name="Installer">The name of the V2077 installer that placed the files.</param>
    /// <param name="Prompted">The questions Vortex would have asked first; the plan answers them with "install anyway".</param>
    public sealed record Planned(string Installer, IReadOnlyList<CyberpunkFileDestination> Files, IReadOnlyList<string> Prompted) : CyberpunkLayoutPlan;

    /// <summary>
    /// Vortex refuses to install this archive.
    /// </summary>
    public sealed record Refused(string Installer, string Message) : CyberpunkLayoutPlan;
}

/// <summary>
/// Decides where the files of a Cyberpunk 2077 mod archive go, the way Vortex's Cyberpunk extension (V2077) does.
/// Done by the Rust library (<c>native/lilypad_core/src/cyberpunk_layout</c>).
/// </summary>
[PublicAPI]
public static class NativeCyberpunkLayout
{
    /// <summary>
    /// Plans one archive. Some layouts depend on what a file says (REDmod <c>info.json</c>, AMM files, presets,
    /// INI files); the planner asks for those, and <paramref name="readText"/> reads them by their path in the
    /// archive.
    /// </summary>
    /// <param name="archiveName">The archive's file name; the mod name V2077 uses for folders is read from it.</param>
    /// <param name="files">Every file in the archive, relative to its root.</param>
    /// <param name="readText">Reads a file of the archive as UTF-8 text.</param>
    /// <exception cref="NativeCallException">The native call failed, or the planner kept asking for files.</exception>
    public static async ValueTask<CyberpunkLayoutPlan> Plan(
        string archiveName,
        IReadOnlyList<string> files,
        Func<string, CancellationToken, ValueTask<string>> readText,
        CancellationToken cancellationToken)
    {
        var contents = new Dictionary<string, string>();
        // The planner asks once per layout it tries that reads files; no layout chain reads more than three times.
        for (var round = 0; round < 4; round++)
        {
            var request = JsonSerializer.SerializeToUtf8Bytes(new PlanRequest(archiveName, files, contents), SetupFingerprint.JsonOptions);
            var json = LilypadCore.CyberpunkLayoutPlan(request);
            var result = JsonSerializer.Deserialize<NativePlan>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");
            switch (result.Kind)
            {
                case "planned":
                    return new CyberpunkLayoutPlan.Planned(result.Installer!, result.Files!, result.Prompted!);
                case "refused":
                    return new CyberpunkLayoutPlan.Refused(result.Installer!, result.Message!);
                case "needContents":
                    foreach (var path in result.Paths!)
                    {
                        if (contents.ContainsKey(path)) throw new NativeCallException($"the planner asked for `{path}` again");
                        contents[path] = await readText(path, cancellationToken);
                    }
                    break;
                default:
                    throw new NativeCallException($"unknown result `{result.Kind}`");
            }
        }

        throw new NativeCallException($"the planner kept asking for file contents of `{archiveName}`");
    }

    /// <summary>
    /// The text of <c>archive/pc/mod/modlist.txt</c> for archives in this load order, as Vortex writes it, or
    /// <c>null</c> when the order is alphabetical (the game's own order) and no modlist is needed.
    /// </summary>
    /// <param name="archives">Archive file names, first to load first.</param>
    /// <exception cref="NativeCallException">The native call failed.</exception>
    public static string? ArchiveModList(IReadOnlyList<string> archives)
    {
        var request = JsonSerializer.SerializeToUtf8Bytes(new ModListRequest(archives), SetupFingerprint.JsonOptions);
        var json = LilypadCore.CyberpunkArchiveModList(request);
        var result = JsonSerializer.Deserialize<ModListResult>(json, SetupFingerprint.JsonOptions) ?? throw new NativeCallException("empty result");
        return result.Modlist;
    }

    private record ModListRequest(IReadOnlyList<string> Archives);

    private record ModListResult(string? Modlist);

    private record PlanRequest(string ArchiveName, IReadOnlyList<string> Files, IReadOnlyDictionary<string, string> Contents);

    private record NativePlan(
        string Kind,
        string? Installer,
        List<CyberpunkFileDestination>? Files,
        List<string>? Prompted,
        List<string>? Paths,
        string? Message);
}
