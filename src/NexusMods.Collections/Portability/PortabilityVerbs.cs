using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Cli;
using NexusMods.Native.Fingerprint;
using NexusMods.Paths;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.Collections.Portability;

internal static class PortabilityVerbs
{
    internal static IServiceCollection AddPortabilityVerbs(this IServiceCollection services) =>
        services
            .AddVerb(() => Export)
            .AddVerb(() => Import)
            .AddVerb(() => Inspect)
            .AddVerb(() => Fingerprint)
            .AddVerb(() => CompareExport);

    [Verb("loadout export", "Exports a loadout to a single setup file that another installation can import")]
    private static async Task<int> Export(
        [Injected] IRenderer renderer,
        [Option("l", "loadout", "Loadout to export")] Loadout.ReadOnly loadout,
        [Option("o", "output", "Setup file to write (.lpd)")] AbsolutePath output,
        [Option("e", "embed-all", "Store every mod in the file, so importing it needs no downloads", true)] bool embedAll,
        [Injected] LoadoutExporter exporter,
        [Injected] CancellationToken token)
    {
        var result = await exporter.Export(loadout, output, new LoadoutExportOptions { EmbedAllFiles = embedAll }, token);
        await renderer.TextLine("Exported {0} mods ({1} files) to {2}", result.ModCount, result.FileCount, result.Path);
        await renderer.TextLine("{0} mods will be downloaded from Nexus Mods on import; {1} files ({2}) are stored in the setup file", result.DownloadCount, result.EmbeddedBlobCount, result.EmbeddedSize);
        return 0;
    }

    [Verb("loadout import", "Imports a setup file as a new loadout")]
    private static async Task<int> Import(
        [Injected] IRenderer renderer,
        [Option("i", "input", "Setup file to import (.lpd)")] AbsolutePath input,
        [Option("n", "name", "Name of the new loadout", true)] string? name,
        [Injected] LoadoutImporter importer,
        [Injected] CancellationToken token)
    {
        var manifest = await LoadoutImporter.ReadManifest(input, token);
        var targets = importer.FindTargets(manifest);
        if (targets.Count == 0)
        {
            await renderer.Error("{0} isn't managed by the app on this machine. Add the game first, then import the setup.", manifest.GameName);
            return -1;
        }

        if (targets.Count > 1)
            await renderer.TextLine("Found {0} installations of {1}; importing into the one at {2}", targets.Count, manifest.GameName, targets[0].LocatorResult.Path);

        try
        {
            var result = await importer.Import(input, targets[0], new LoadoutImportOptions { Name = name }, token);
            await renderer.TextLine("Imported `{0}` as loadout `{1}`", manifest.LoadoutName, result.Loadout.Name);
            await renderer.TextLine("Downloaded {0} mods, reused {1} from the library, restored {2} files from the setup file", result.Downloaded, result.ReusedFromLibrary, result.RestoredFromPackage);
            if (result.RelinkedCollections > 0)
                await renderer.TextLine("Kept the Nexus Mods link of {0} collection(s)", result.RelinkedCollections);
            foreach (var warning in result.Warnings)
                await renderer.TextLine("Warning: {0}", warning);
            return 0;
        }
        catch (ManualDownloadsRequiredException e)
        {
            await renderer.Error(e.Message);
            await renderer.Table(["Mod", "Download page"], e.Downloads.Select(d => new object[] { d.Name, d.Uri.ToString() }));
            return -1;
        }
    }

    [Verb("loadout inspect-export", "Shows what a setup file contains, without importing it")]
    private static async Task<int> Inspect(
        [Injected] IRenderer renderer,
        [Option("i", "input", "Setup file to inspect (.lpd)")] AbsolutePath input,
        [Injected] CancellationToken token)
    {
        var manifest = await LoadoutImporter.ReadManifest(input, token);
        await renderer.TextLine("Loadout: {0}", manifest.LoadoutName);
        await renderer.TextLine("Game: {0} ({1}, version {2})", manifest.GameName, manifest.Store, manifest.GameVersion ?? "unknown");
        await renderer.TextLine("Made by {0} on {1:u}", manifest.CreatedBy, manifest.CreatedAt);
        await renderer.TextLine("Setup fingerprint: {0}", manifest.Fingerprint ?? "not stored");
        await renderer.TextLine("Mods to download: {0}; stored files: {1}",
            manifest.LibraryItems.Count(x => x.Source == PackageLibraryItemSource.NexusMods),
            manifest.Blobs.Count);

        if (manifest.Collections.Count > 0)
        {
            await renderer.Table(["Collection", "Nexus Mods slug", "Revision"],
                manifest.Collections.Select(c => new object[] { c.Name, c.Slug ?? "-", c.Revision?.ToString() ?? "-" }));
        }

        return 0;
    }

    [Verb("loadout fingerprint", "Shows the same-setup fingerprint of a loadout's game folder, to compare with another machine")]
    private static async Task<int> Fingerprint(
        [Injected] IRenderer renderer,
        [Option("l", "loadout", "Loadout whose game folder to scan")] Loadout.ReadOnly loadout,
        [Option("o", "output", "Write the full file list (JSON) to this file", true)] string? output,
        [Injected] SetupFingerprintService fingerprintService,
        [Injected] IFileSystem fileSystem,
        [Injected] CancellationToken token)
    {
        if (!SetupFingerprintService.IsApplied(loadout))
            await renderer.TextLine("Warning: `{0}` isn't the loadout applied to the game folder, so the folder shows another setup", loadout.Name);

        var manifest = await fingerprintService.ScanGameFolder(loadout, cancellationToken: token);
        await renderer.TextLine("Setup fingerprint: {0} ({1} files, {2})", manifest.Fingerprint, manifest.FileCount, Size.From(manifest.TotalSize));
        foreach (var skipped in manifest.Skipped)
            await renderer.TextLine("Warning: couldn't read {0}: {1}", skipped.Path, skipped.Reason);

        if (!string.IsNullOrWhiteSpace(output))
        {
            await using var stream = fileSystem.FromUnsanitizedFullPath(output).Create();
            await System.Text.Json.JsonSerializer.SerializeAsync(stream, manifest, SetupFingerprint.JsonOptions, token);
        }

        return 0;
    }

    [Verb("loadout compare-export", "Checks that this machine's game folder has the same files as the machine a setup file was exported from")]
    private static async Task<int> CompareExport(
        [Injected] IRenderer renderer,
        [Option("l", "loadout", "Loadout whose game folder to check")] Loadout.ReadOnly loadout,
        [Option("i", "input", "Setup file (.lpd) to compare with")] AbsolutePath input,
        [Injected] SetupFingerprintService fingerprintService,
        [Injected] CancellationToken token)
    {
        if (!SetupFingerprintService.IsApplied(loadout))
            await renderer.TextLine("Warning: `{0}` isn't the loadout applied to the game folder; apply it first for a meaningful check", loadout.Name);

        var result = await fingerprintService.CompareWithPackage(loadout, input, cancellationToken: token);
        if (result is null)
        {
            await renderer.TextLine("{0} has no setup fingerprint (made by an older version, or its loadout wasn't applied when exported)", input.FileName);
            return 0;
        }

        var comparison = result.Comparison;
        if (comparison.Same)
        {
            await renderer.TextLine("Same setup: this game folder has exactly the files of the exporting machine ({0})", comparison.ActualFingerprint);
            return 0;
        }

        await renderer.TextLine("Warning: different setup. {0} files missing, {1} extra, {2} changed", comparison.Missing.Count, comparison.Extra.Count, comparison.Changed.Count);
        await renderer.Table(["Difference", "File"],
            comparison.Missing.Select(f => new object[] { "missing", f.Path })
                .Concat(comparison.Extra.Select(f => new object[] { "extra", f.Path }))
                .Concat(comparison.Changed.Select(f => new object[] { "changed", f.Path })));

        // A difference is a warning, not an error.
        return 0;
    }
}
