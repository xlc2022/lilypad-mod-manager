using System.Collections.ObjectModel;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DynamicData;
using DynamicData.Binding;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.App.UI.Controls.LoadoutCard;
using NexusMods.App.UI.Dialog;
using NexusMods.App.UI.Dialog.Enums;
using NexusMods.App.UI.Overlays;
using NexusMods.App.UI.Overlays.Generic.MessageBox.Ok;
using NexusMods.Collections.Portability;
using NexusMods.App.UI.Pages.LoadoutPage;
using NexusMods.App.UI.Pages.MyLoadouts;
using NexusMods.App.UI.Resources;
using NexusMods.App.UI.Windows;
using NexusMods.App.UI.WorkspaceSystem;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.UI.Sdk;
using NexusMods.UI.Sdk.Dialog;
using NexusMods.UI.Sdk.Dialog.Enums;
using ReactiveUI;

namespace NexusMods.App.UI.Pages.MyLoadouts.GameLoadoutsSectionEntry;

public class GameLoadoutsSectionEntryViewModel : AViewModel<IGameLoadoutsSectionEntryViewModel>, IGameLoadoutsSectionEntryViewModel
{
    private static readonly CardViewModelComparer CardComparerInstance = new();
    private readonly CompositeDisposable _compositeDisposable;
    private readonly IWindowManager _windowManager;
    private readonly ReadOnlyObservableCollection<IViewModelInterface> _loadoutCardViewModels;
    private readonly ReadOnlyObservableCollection<IViewModelInterface> _cardViewModels;
    private readonly SourceList<IViewModelInterface> _cardViewModelsSourceList = new();
    public string HeadingText { get; }
    public ReadOnlyObservableCollection<IViewModelInterface> CardViewModels => _cardViewModels;


    /// <param name="anyLoadout">Any loadout of the game.</param>
    public GameLoadoutsSectionEntryViewModel(Loadout.ReadOnly anyLoadout, IConnection conn, IServiceProvider serviceProvider, IWindowManager windowManager)
    {
        _compositeDisposable = new CompositeDisposable();
        _windowManager = windowManager;

        var loadoutManager = serviceProvider.GetRequiredService<ILoadoutManager>();
        var game = anyLoadout.Game;
        var isGameFound = serviceProvider.GetRequiredService<IGameRegistry>().TryGetGameInstallation(anyLoadout, out var gameInstallation);

        var heading = string.Format(Language.MyLoadoutsGameSectionHeading, game.DisplayName);
        HeadingText = isGameFound ? heading : string.Format(Language.Loadout_GameNotFound__0_, heading);

        Loadout.ObserveAll(conn)
            .Filter(l => l.IsVisible() && l.InstallationId == anyLoadout.InstallationId)
            .Transform(loadout =>
                {
                    return (IViewModelInterface)new LoadoutCardViewModel(loadout, conn, serviceProvider)
                    {
                        VisitLoadoutCommand = isGameFound
                            ? ReactiveCommand.Create(() => NavigateToLoadout(loadout))
                            : ReactiveCommand.CreateFromTask(() => MessageBoxOkViewModel.Show(serviceProvider, Language.Loadout_GameNotFound_Title, string.Format(Language.Loadout_GameNotFound_Description, game.DisplayName))),
                    };
                }
            )
            .Bind(out _loadoutCardViewModels)
            .Subscribe()
            .DisposeWith(_compositeDisposable);

        // Loadouts can only be created for a game that is there
        if (gameInstallation is not null)
        {
            var createNewLoadoutCard = new CreateNewLoadoutCardViewModel()
            {
                AddLoadoutCommand = ReactiveCommand.CreateFromTask(async () =>
                {
                    await loadoutManager.CreateLoadout(gameInstallation);
                }),
                ImportLoadoutCommand = ReactiveCommand.CreateFromTask(() => ImportLoadout(serviceProvider, gameInstallation)),
            };

            _cardViewModelsSourceList.Add(createNewLoadoutCard);
        }

        _cardViewModelsSourceList.Connect()
            .Merge(_loadoutCardViewModels.ToObservableChangeSet())
            .Sort(CardComparerInstance)
            .OnUI()
            .Bind(out _cardViewModels)
            .SubscribeWithErrorLogging()
            .DisposeWith(_compositeDisposable);
    }

    private class CardViewModelComparer : IComparer<IViewModelInterface>
    {
        public int Compare(IViewModelInterface? x, IViewModelInterface? y)
        {
            if (x == null) return y == null ? 0 : -1;
            if (y == null) return 1;

            // Prioritize CreateNewLoadoutCardViewModel to always come first.
            if (x is CreateNewLoadoutCardViewModel) return -1;
            if (y is CreateNewLoadoutCardViewModel) return 1;

            return (x, y) switch
            {
                (LoadoutCardViewModel lx, LoadoutCardViewModel ly) => DateTimeOffset.Compare(lx.LoadoutVal.GetCreatedAt(), ly.LoadoutVal.GetCreatedAt()),
                (SkeletonLoadoutCardViewModel sx, SkeletonLoadoutCardViewModel sy) => string.Compare(sx.LoadoutName, sy.LoadoutName, StringComparison.Ordinal),
                (LoadoutCardViewModel lxs, SkeletonLoadoutCardViewModel sys) => -1,
                (SkeletonLoadoutCardViewModel sxs, LoadoutCardViewModel lys) => 1,
                _ => 0,
            };
        }
    }


    private async Task ImportLoadout(IServiceProvider serviceProvider, GameInstallation gameInstallation)
    {
        var avaloniaInterop = serviceProvider.GetRequiredService<IAvaloniaInterop>();
        var paths = await avaloniaInterop.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Language.LoadoutImport_PickerTitle,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(Language.LoadoutPortability_FileTypeName) { Patterns = ["*" + LoadoutPackage.Extension] },
            ],
        });
        if (paths.Length == 0) return;

        try
        {
            var importer = serviceProvider.GetRequiredService<LoadoutImporter>();
            var manifest = await LoadoutImporter.ReadManifest(paths[0]);

            var windowManager = serviceProvider.GetRequiredService<IWindowManager>();
            var options = await AskImportOptions(
                manifest.LoadoutName,
                initialName => LoadoutNamePrompt.Ask(
                    dialog => windowManager.ShowDialog(dialog, DialogWindowType.Modal),
                    LoadoutNamePrompt.ImportDialog,
                    initialName
                ),
                // The file hash database is frozen, so a store patch released after it was built isn't in it and
                // the app can't name this machine's version. Ask the user to name it, so the loadout records a
                // version instead of an unknown one. Games that report their installed version don't need it.
                () => gameInstallation.Game is IHaveInstalledGameVersion
                    ? Task.FromResult<VanityVersion?>(null)
                    : AskForUnknownGameVersion(serviceProvider, manifest, gameInstallation)
            );
            if (options is null) return;

            // The import can take minutes: it downloads the setup's mods, extracts the package and writes the
            // loadout. Show a progress overlay the user can cancel. The importer stops at its next checkpoint,
            // and it writes records only once every file is in place, so a cancelled import leaves no loadout.
            var progress = new LoadoutImportProgressOverlayViewModel(options.Name ?? manifest.LoadoutName);
            serviceProvider.GetRequiredService<IOverlayController>().Enqueue(progress);

            LoadoutImportResult? result;
            try
            {
                result = await RunUnlessCancelledByUser(
                    token => Task.Run(() => importer.Import(paths[0], gameInstallation, options, token)),
                    progress.CancellationToken
                );
            }
            finally
            {
                progress.Close();
            }
            if (result is null) return;

            var description = string.Format(Language.LoadoutImport_DoneDescription, result.Loadout.Name);
            var details = result.Warnings.Count == 0 ? null : string.Join("\n", result.Warnings.Select(w => "- " + w));
            await MessageBoxOkViewModel.Show(serviceProvider, Language.LoadoutImport_DoneTitle, description, details);
        }
        catch (ManualDownloadsRequiredException e)
        {
            var details = string.Join("\n", e.Downloads.Select(d => $"- [{d.Name}]({d.Uri})"));
            await MessageBoxOkViewModel.Show(serviceProvider, Language.LoadoutImport_FailedTitle, e.Message, details);
        }
        catch (OperationCanceledException e)
        {
            serviceProvider.GetRequiredService<ILogger<GameLoadoutsSectionEntryViewModel>>().LogError(e, "Import of setup file {Path} was interrupted", paths[0]);
            await MessageBoxOkViewModel.Show(serviceProvider, Language.LoadoutImport_FailedTitle, Language.LoadoutImport_InterruptedDescription);
        }
        catch (Exception e)
        {
            serviceProvider.GetRequiredService<ILogger<GameLoadoutsSectionEntryViewModel>>().LogError(e, "Failed to import setup file {Path}", paths[0]);
            await MessageBoxOkViewModel.Show(serviceProvider, Language.LoadoutImport_FailedTitle, e.Message);
        }
    }

    /// <summary>
    /// Runs the import and returns null when the user cancelled it. A download that times out, or is cancelled on
    /// the Downloads page, also ends in an <see cref="OperationCanceledException"/>; that one is a failure and is thrown.
    /// </summary>
    internal static async Task<T?> RunUnlessCancelledByUser<T>(Func<CancellationToken, Task<T>> import, CancellationToken userCancellation)
        where T : class
    {
        try
        {
            return await import(userCancellation);
        }
        catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Asks the user for the name of the imported loadout (prefilled from the setup file), then for anything else
    /// the import needs. Returns null when the user cancelled, before anything is downloaded or created.
    /// </summary>
    internal static async Task<LoadoutImportOptions?> AskImportOptions(
        string exportedName,
        Func<string, Task<string?>> askName,
        Func<Task<VanityVersion?>> askGameVersion)
    {
        var name = await askName(exportedName);
        if (name is null) return null;

        var gameVersion = await askGameVersion();
        return new LoadoutImportOptions { Name = name, GameVersion = gameVersion };
    }

    /// <summary>
    /// Asks the user for the game version when the app can't resolve this machine's store version from the frozen
    /// file hash database. Returns the version to record, or null to import with the app's default (unknown).
    /// </summary>
    private async Task<VanityVersion?> AskForUnknownGameVersion(IServiceProvider serviceProvider,
        LoadoutPackageManifest manifest, GameInstallation installation)
    {
        // The version is only unknown when the store version isn't in the file hash database
        var loadoutManager = serviceProvider.GetRequiredService<ILoadoutManager>();
        if (await loadoutManager.IsGameVersionKnown(installation)) return null;

        var windowManager = serviceProvider.GetRequiredService<IWindowManager>();
        var knownVersions = await loadoutManager.GetKnownGameVersions(installation);
        var knownHint = knownVersions.Count > 0
            ? $" Known versions include {string.Join(", ", knownVersions.Take(5).Select(v => v.Value))}."
            : string.Empty;
        var text = string.Format(Language.LoadoutImport_UnknownVersionText,
            manifest.GameVersion ?? "an unknown version", installation.LocatorResult.Store.Value,
            manifest.GameName, installation.LocatorResult.Store.Value) + knownHint;

        var dialog = DialogFactory.CreateStandardDialog(
            Language.LoadoutImport_UnknownVersionTitle,
            new StandardDialogParameters
            {
                Text = text,
                InputLabel = Language.LoadoutImport_UnknownVersionInputLabel,
                InputWatermark = Language.LoadoutImport_UnknownVersionInputWatermark,
            },
            [
                DialogStandardButtons.No,
                new DialogButtonDefinition(
                    Language.LoadoutImport_UnknownVersionNameButton,
                    ButtonDefinitionId.Accept,
                    ButtonAction.Accept,
                    ButtonStyling.Primary
                ),
            ],
            DialogWindowSize.Small
        );

        var result = await windowManager.ShowDialog(dialog, DialogWindowType.Modal);
        if (result.ButtonId != ButtonDefinitionId.Accept) return null;

        var typed = result.InputText?.Trim();
        return string.IsNullOrEmpty(typed) ? null : VanityVersion.From(typed);
    }

    private void NavigateToLoadout(Loadout.ReadOnly loadout)
    {
        var loadoutId = loadout.LoadoutId;
        Dispatcher.UIThread.Invoke(() =>
            {
                var workspaceController = _windowManager.ActiveWorkspaceController;

                workspaceController.ChangeOrCreateWorkspaceByContext(
                    context => context.LoadoutId == loadoutId,
                    () => new PageData
                    {
                        FactoryId = LoadoutPageFactory.StaticId,
                        Context = new LoadoutPageContext
                        {
                            LoadoutId = loadoutId,
                            GroupScope = Optional<CollectionGroupId>.None,
                        },
                    },
                    () => new LoadoutContext
                    {
                        LoadoutId = loadoutId,
                    }
                );
            }
        );
    }

    public void Dispose()
    {
        _compositeDisposable.Dispose();
    }
}
