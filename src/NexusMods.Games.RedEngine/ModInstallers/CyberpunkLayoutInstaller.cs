using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Library.Installers;
using NexusMods.Abstractions.Loadouts;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Native.Games;
using NexusMods.Paths;
using NexusMods.Paths.Trees;
using NexusMods.Paths.Trees.Traits;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Games.RedEngine.ModInstallers;

/// <summary>
/// Installs every Cyberpunk 2077 mod archive that isn't a FOMOD installer, placing its files the way Vortex's
/// Cyberpunk extension (V2077) does. Most Cyberpunk collections are made with Vortex and list only archives, so they
/// work as their curators tested them only if Lilypad places the files the same way. The decisions are made by the
/// Rust library (<see cref="NativeCyberpunkLayout"/>); this installer reads the files it asks for and records the
/// result in the loadout.
/// </summary>
/// <remarks>
/// Where Vortex would ask first (old framework versions, protected config files, archives no layout fits), the files
/// are installed as if the user agreed, and the question is logged. Where Vortex refuses an archive, so does this
/// installer, with Vortex's message.
/// </remarks>
public class CyberpunkLayoutInstaller : ALibraryArchiveInstaller
{
    private readonly IFileStore _fileStore;

    /// <summary>
    /// DI constructor.
    /// </summary>
    public CyberpunkLayoutInstaller(IServiceProvider serviceProvider)
        : base(serviceProvider, serviceProvider.GetRequiredService<ILogger<CyberpunkLayoutInstaller>>())
    {
        _fileStore = serviceProvider.GetRequiredService<IFileStore>();
    }

    /// <inheritdoc />
    public override async ValueTask<InstallerResult> ExecuteAsync(
        LibraryArchive.ReadOnly libraryArchive,
        LoadoutItemGroup.New loadoutGroup,
        ITransaction tx,
        Loadout.ReadOnly loadout,
        CancellationToken cancellationToken)
    {
        var tree = libraryArchive.GetTree();
        var files = tree.GetFiles<LibraryArchiveTree, RelativePath>()
            .ToDictionary(f => f.Item.Path.ToString(), f => f, StringComparer.Ordinal);
        if (files.Count == 0) return new NotSupported(Reason: "The archive has no files");

        var archiveName = libraryArchive.AsLibraryFile().FileName.ToString();
        var plan = await NativeCyberpunkLayout.Plan(archiveName, files.Keys.ToArray(), ReadText, cancellationToken);

        switch (plan)
        {
            case CyberpunkLayoutPlan.Refused refused:
                throw new CyberpunkModRefusedException(archiveName, refused.Installer, refused.Message);
            case CyberpunkLayoutPlan.Planned planned:
                foreach (var question in planned.Prompted)
                    Logger.LogInformation("Installing `{Archive}` without asking: {Question}", archiveName, question);

                foreach (var file in planned.Files)
                {
                    var node = files[file.Source];
                    node.ToLoadoutFile(loadout.Id, loadoutGroup.Id, tx, new GamePath(LocationId.Game, RelativePath.FromUnsanitizedInput(file.Destination)));
                }

                Logger.LogDebug("`{Archive}` placed by {Installer}: {Count} files", archiveName, planned.Installer, planned.Files.Count);
                return new Success();
            default:
                throw new InvalidOperationException($"Unknown plan {plan}");
        }

        async ValueTask<string> ReadText(string path, CancellationToken token)
        {
            var hash = files[path].Item.LibraryFile.Value.Hash;
            await using var stream = await _fileStore.GetFileStream(hash, token);
            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync(token);
        }
    }
}

/// <summary>
/// Vortex's Cyberpunk extension refuses to install this archive, and so does Lilypad.
/// </summary>
public class CyberpunkModRefusedException(string archiveName, string installer, string message)
    : Exception($"`{archiveName}` can't be installed ({installer}): {message}");
