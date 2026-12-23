using System.Collections.Frozen;
using System.Diagnostics;
using System.Text.RegularExpressions;
using FomodInstaller.Interface;
using FomodInstaller.Scripting;
using FomodInstaller.Scripting.XmlScript;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using NexusMods.Abstractions.GuidedInstallers;
using NexusMods.Abstractions.Library.Installers;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.FOMOD.CoreDelegates;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using IFileSystem = NexusMods.Paths.IFileSystem;
using FomodMod = FomodInstaller.Interface.Mod;
using ContextDelegates = NexusMods.Games.FOMOD.CoreDelegates.ContextDelegates;
using PluginDelegates = NexusMods.Games.FOMOD.CoreDelegates.PluginDelegates;

namespace NexusMods.Games.FOMOD;

public partial class FomodXmlInstaller : ALibraryArchiveInstaller
{
    private readonly XmlScriptType _scriptType = new();
    private readonly ILogger<FomodXmlInstaller> _logger;
    private readonly GamePath _fomodInstallationPath;
    private readonly IFileSystem _fileSystem;
    private readonly TemporaryFileManager _temporaryFileManager;
    private readonly IFileStore _fileStore;
    private readonly GuidedInstallerQueue _guidedInstallerQueue;

    /// <summary>
    /// Creates a new instance of <see cref="FomodXmlInstaller"/> given the provided <paramref name="provider"/> and <paramref name="fomodInstallationPath"/>.
    /// </summary>
    /// <param name="provider"></param>
    /// <param name="fomodInstallationPath"></param>
    /// <returns></returns>
    public static FomodXmlInstaller Create(IServiceProvider provider, GamePath fomodInstallationPath)
    {
        return new FomodXmlInstaller(provider, provider.GetRequiredService<ILogger<FomodXmlInstaller>>(), fomodInstallationPath);
    }

    private FomodXmlInstaller(
        IServiceProvider serviceProvider,
        ILogger<FomodXmlInstaller> logger,
        GamePath fomodInstallationPath) : base(serviceProvider, logger)
    {
        _logger = logger;
        _fomodInstallationPath = fomodInstallationPath;

        _guidedInstallerQueue = serviceProvider.GetRequiredService<GuidedInstallerQueue>();
        _temporaryFileManager = serviceProvider.GetRequiredService<TemporaryFileManager>();
        _fileSystem = serviceProvider.GetRequiredService<IFileSystem>();
        _fileStore = serviceProvider.GetRequiredService<IFileStore>();
    }

    public override async ValueTask<InstallerResult> ExecuteAsync(
        LibraryArchive.ReadOnly libraryArchive,
        LoadoutItemGroup.New loadoutGroup,
        ITransaction transaction,
        Loadout.ReadOnly loadout,
        CancellationToken cancellationToken)
    {
        return await ExecuteAsync(libraryArchive, loadoutGroup, transaction, loadout, null, cancellationToken);
    }

    public async ValueTask<InstallerResult> ExecuteAsync(
        LibraryArchive.ReadOnly libraryArchive,
        LoadoutItemGroup.New loadoutGroup,
        ITransaction transaction,
        Loadout.ReadOnly loadout,
        FomodOption[]? options,
        CancellationToken cancellationToken)
    {
        if (!libraryArchive.Children.TryGetFirst(x => x.Path.EndsWith(FomodConstants.XmlConfigRelativePath), out var xmlFile))
            return new NotSupported(Reason: "Found no FOMOD data in the archive");

        // `foo/bar/baz/fomod/ModuleConfig.xml` -> `foo/bar/baz`
        // `fomod/ModuleConfig.xml` -> empty string
        var fomodPathPrefix = xmlFile.Path.Parent.Parent;
        var pathPrefixDropCount = fomodPathPrefix.Length == 0 ? 0 : fomodPathPrefix.Depth + 1;

        var fomodArchiveFiles = libraryArchive.Children
            .Where(x => x.Path.InFolder(fomodPathPrefix))
            .Select(x => new KeyValuePair<RelativePath, LibraryArchiveFileEntry.ReadOnly>(x.Path.DropFirst(pathPrefixDropCount), x))
            .DistinctBy(kv => kv.Key)
            .ToFrozenDictionary(kv => kv.Key, kv => kv.Value);

        var mod = new FomodMod(
            listModFiles: fomodArchiveFiles.Keys.Select(static x => x.ToString()).ToList(),
            stopPatterns: FomodConstants.StopPattern,
            installScriptPath: xmlFile.Path.DropFirst(pathPrefixDropCount), 
            tempFolderPath: string.Empty,
            scriptType: _scriptType
        );

        // NOTE(erri120): We're loading the script manually, otherwise the FOMOD library will load the script from the file system
        await mod.InitializeWithoutLoadingScript();

        var rawScript = await LoadScript(xmlFile.AsLibraryFile().Hash, cancellationToken);
        var installScript = (XmlScript)_scriptType.LoadScript(rawScript, true);
        FixScript(installScript, fomodArchiveFiles, _logger);

        var modName = libraryArchive.AsLibraryFile().AsLibraryItem().Name;

        await using var scope = ServiceProvider.CreateAsyncScope();
        IGuidedInstaller guidedInstaller;
        IDisposable? turn = null;
        if (options is not null)
        {
            // NOTE(halgari) The support for passing in presets to the installer is utterly broken. So we're going to
            // something different: we will create a new guided installer that will simply emit the user choices based on the
            // provided options.
            guidedInstaller = new PresetGuidedInstaller(options, installScript);
        }
        else
        {
            guidedInstaller = scope.ServiceProvider.GetRequiredService<IGuidedInstaller>();
            if (installScript.InstallSteps.Count > 0) turn = await _guidedInstallerQueue.WaitForTurn(cancellationToken);
        }

        using var guidedInstallerTurn = turn;

        // Other mods may have been installed while this one waited for its turn
        var currentLoadout = Loadout.Load(loadout.Db.Connection.Db, loadout);
        var context = new ContextDelegates(ServiceProvider.GetRequiredService<ILogger<ContextDelegates>>(), () => GetGameVersion(currentLoadout));
        var installedFiles = AsksForFiles(rawScript)
            ? await InstalledFiles.Load(ServiceProvider, currentLoadout, loadoutGroup.GetLoadoutItem(transaction).ParentId)
            : InstalledFiles.None;
        var plugins = new PluginDelegates(_fomodInstallationPath, installedFiles);
        var ui = new UiDelegates(ServiceProvider.GetRequiredService<ILogger<UiDelegates>>(), guidedInstaller, fomodArchiveFiles);
        var delegates = new InstallerDelegates(context, plugins, ui);

        // The prerequisites were met where the choices were saved. Here they can be mods of the same collection that aren't
        // installed yet.
        if (options is not null && installScript.ModPrerequisites is { } prerequisites)
        {
            var state = new ConditionStateManager();
            if (!prerequisites.GetIsFulfilled(state, delegates))
                _logger.LogWarning("Installing `{Mod}` with saved choices although a prerequisite isn't met: {Reason}", modName, prerequisites.GetMessage(state, delegates, invert: false));
            installScript.ModPrerequisites = null;
        }

        var execution = ExecuteScript(_scriptType.CreateExecutor(mod, delegates), installScript, ui);
        await ui.RunAsync(cancellationToken);
        var instructions = await execution;

        var errors = instructions.Where(instruction => instruction.type == "error").ToArray();
        var fatalErrors = errors.Where(error => error.value == "fatal").ToArray();
        if (fatalErrors.Length != 0) throw new Exception(string.Join("; ", fatalErrors.Select(err => err.source)));

        foreach (var warning in instructions.Where(instruction => instruction.type == "unsupported"))
            _logger.LogWarning("Installer uses unsupported function: {}", warning.source);

        var problems = errors.Select(error => error.source).ToList();
        InstructionsToLoadoutItems(transaction, loadout, loadoutGroup,instructions, fomodArchiveFiles, _fomodInstallationPath, problems);

        if (problems.Count > 0)
        {
            _logger.LogWarning("Installed `{Mod}` without the parts its installer had problems with: {Problems}", modName, string.Join("; ", problems));
            ServiceProvider.GetRequiredService<IInstallerWarningReporter>().ReportInstallerProblems(modName, problems);
        }

        if (context.WasUnknownGameVersionRequested)
        {
            _logger.LogWarning("The installer of `{Mod}` checks the game version, which isn't known. Treated the checks as met", modName);
            ServiceProvider.GetRequiredService<IInstallerWarningReporter>().ReportUnknownGameVersion(modName);
        }

        return new Success();
    }

    private static async Task<IList<Instruction>> ExecuteScript(IScriptExecutor executor, IScript script, UiDelegates ui)
    {
        try
        {
            return await executor.Execute(script, "", null);
        }
        finally
        {
            // The library doesn't end the dialog if the script fails before its first step
            ui.EndDialog();
        }
    }

    private string? GetGameVersion(Loadout.ReadOnly loadout)
    {
        if (loadout.InstallationInstance.Game is IHaveInstalledGameVersion versionReader)
        {
            try
            {
                return versionReader.ReadInstalledGameVersion(loadout.InstallationInstance);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Can't read the version of {Game}", loadout.InstallationInstance.Game.DisplayName);
                return null;
            }
        }

        return loadout.GameVersion == VanityVersion.DefaultValue ? null : loadout.GameVersion.Value;
    }

    /// <summary>
    /// Whether the script has conditions on files, so that their state is only gathered if needed. Old scripts spell them
    /// <c>dependancy</c> or <c>fileDependancy</c>.
    /// </summary>
    private static bool AsksForFiles(string rawScript) => FileConditionRegex().IsMatch(rawScript);

    [GeneratedRegex("fileDepend|<dependancy", RegexOptions.IgnoreCase)]
    private static partial Regex FileConditionRegex();

    private async ValueTask<string> LoadScript(Hash hash, CancellationToken cancellationToken = default)
    {
        await using var stream = await _fileStore.GetFileStream(hash, cancellationToken);
        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream, cancellationToken);
        return FomodScriptText.Decode(memoryStream.ToArray());
    }

    private static void FixScript(
        IScript script,
        FrozenDictionary<RelativePath, LibraryArchiveFileEntry.ReadOnly> fomodArchiveFiles,
        ILogger? logger = null)
    {
        Debug.Assert(script is XmlScript);
        if (script is not XmlScript xmlScript) return;

        FixPaths(fomodArchiveFiles, xmlScript.RequiredInstallFiles);
        FixPaths(fomodArchiveFiles, xmlScript.ConditionallyInstalledFileSets.SelectMany(x => x.Files));

        foreach (var option in xmlScript.InstallSteps.SelectMany(x => x.OptionGroups).SelectMany(x => x.Options))
        {
            option.ImagePath = FixPath(option.ImagePath, fomodArchiveFiles, logger: logger);
            FixPaths(fomodArchiveFiles, option.Files, logger: logger);
        }
    }

    private static void FixPaths(
        FrozenDictionary<RelativePath, LibraryArchiveFileEntry.ReadOnly> fomodArchiveFiles,
        IEnumerable<InstallableFile> installableFiles,
        ILogger? logger = null)
    {
        foreach (var installableFile in installableFiles)
        {
            installableFile.Source = FixPath(installableFile.Source, fomodArchiveFiles, isDirectory: installableFile.IsFolder, logger: logger);
            installableFile.Destination = RelativePath.FromUnsanitizedInput(RemoveRoot(installableFile.Destination));
        }
    }

    private static readonly char[] TrimChars = ['\\', '/'];
    internal static ReadOnlySpan<char> RemoveRoot(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return ReadOnlySpan<char>.Empty;
        ReadOnlySpan<char> span = input;
        return span.TrimStart(TrimChars);
    }

    internal static string FixPath(
        string? input,
        FrozenDictionary<RelativePath, LibraryArchiveFileEntry.ReadOnly> fomodArchiveFiles,
        bool isDirectory = false,
        ILogger? logger = null)
    {
        var span = RemoveRoot(input);
        if (span.IsEmpty) return string.Empty;

        var path = RelativePath.FromUnsanitizedInput(span);
        if (isDirectory || fomodArchiveFiles.ContainsKey(path)) return path.ToString();

        logger?.LogWarning("Didn't find matching archive file for referenced file in FOMOD `{OldPath}` -> `{NewPath}`", input, path);
        return input ?? string.Empty;
    }

    private void InstructionsToLoadoutItems(
        ITransaction transaction,
        LoadoutId loadoutId,
        LoadoutItemGroup.New loadoutGroup,
        IList<Instruction> instructions,
        FrozenDictionary<RelativePath, LibraryArchiveFileEntry.ReadOnly> fomodArchiveFiles,
        GamePath gamePath,
        List<string> problems)
    {
        // The library only recognizes the same destination in the same spelling. Paths in a loadout ignore the case.
        var copies = new Dictionary<GamePath, Instruction>();

        foreach (var instruction in instructions)
        {
            if (instruction.type == "copy")
            {
                // `.` is a usual way to say "the game folder"
                var parts = RelativePath.FromUnsanitizedInput(instruction.destination).ToString().Split('/').Where(static part => part != ".");
                var dest = RelativePath.FromUnsanitizedInput(string.Join('/', parts));
                if (dest.Parts.Contains(".."))
                    throw new InvalidOperationException($"The mod wasn't installed: it wants to put a file at `{dest}`, which is outside the game folder.");

                var target = new GamePath(gamePath.LocationId, gamePath.Path.Join(dest));
                if (copies.TryGetValue(target, out var other) && !Overrides(instruction, other)) continue;

                // Removed first to use the spelling of the winner
                copies.Remove(target);
                copies.Add(target, instruction);
            }
            else if (instruction.type is "error" or "unsupported")
            {
                // Handled by the caller
            }
            // TODO: "mkdir" - not sure if we need/want this
            // TODO: "enableallplugins"
            // "iniedit" - only supported by c# script and modscript installers atm
            // "generatefile" - only supported by c# script installers
            // "enableplugin" - supported in the fomod-installer module but doesn't seem to be emitted anywhere
            else
            {
                _logger.LogWarning("Unknown FOMOD instruction type: {Type}", instruction.type);
            }
        }

        foreach (var (target, instruction) in copies)
        {
            ConvertInstructionCopy(transaction, instruction, target, loadoutGroup, loadoutId, fomodArchiveFiles, problems);
        }
    }

    /// <summary>
    /// The rule of the library: the higher priority wins, then the source that sorts last.
    /// </summary>
    private static bool Overrides(Instruction instruction, Instruction other)
    {
        if (instruction.priority != other.priority) return instruction.priority > other.priority;
        return string.CompareOrdinal(instruction.source, other.source) > 0;
    }

    private void ConvertInstructionCopy(
        ITransaction transaction,
        Instruction instruction,
        GamePath target,
        LoadoutItemGroup.New loadoutGroup,
        LoadoutId loadoutId,
        FrozenDictionary<RelativePath, LibraryArchiveFileEntry.ReadOnly> fomodArchiveFiles,
        List<string> problems)
    {
        var src = RelativePath.FromUnsanitizedInput(instruction.source);

        if (!fomodArchiveFiles.TryGetValue(src, out var libraryArchiveFile))
        {
            problems.Add($"Source doesn't match any files: \"{src}\"");
            return;
        }

        _ = new LoadoutFile.New(transaction, out var id)
        {
            LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(transaction, id)
            {
                LoadoutItem = new LoadoutItem.New(transaction, id)
                {
                    LoadoutId = loadoutId,
                    Name = libraryArchiveFile.Path.FileName,
                    ParentId = loadoutGroup,
                },
                TargetPath = target.ToGamePathParentTuple(loadoutId),
            },
            Hash = libraryArchiveFile.AsLibraryFile().Hash,
            Size = libraryArchiveFile.AsLibraryFile().Size,
        };
    }
}
