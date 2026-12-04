using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Cli;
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
            .AddVerb(() => Inspect);

    [Verb("loadout export", "Exports a loadout to a single setup file that another installation can import")]
    private static async Task<int> Export(
        [Injected] IRenderer renderer,
        [Option("l", "loadout", "Loadout to export")] Loadout.ReadOnly loadout,
        [Option("o", "output", "Setup file to write (.lilypad)")] AbsolutePath output,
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
        [Option("i", "input", "Setup file to import (.lilypad)")] AbsolutePath input,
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
        [Option("i", "input", "Setup file to inspect (.lilypad)")] AbsolutePath input,
        [Injected] CancellationToken token)
    {
        var manifest = await LoadoutImporter.ReadManifest(input, token);
        await renderer.TextLine("Loadout: {0}", manifest.LoadoutName);
        await renderer.TextLine("Game: {0} ({1}, version {2})", manifest.GameName, manifest.Store, manifest.GameVersion ?? "unknown");
        await renderer.TextLine("Made by {0} on {1:u}", manifest.CreatedBy, manifest.CreatedAt);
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
}
