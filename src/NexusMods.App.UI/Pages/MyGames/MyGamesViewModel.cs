using System.Collections.ObjectModel;
using System.Reactive.Disposables;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DynamicData;
using DynamicData.Binding;
using DynamicData.Kernel;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.App.UI.Controls.GameWidget;
using NexusMods.App.UI.Resources;
using NexusMods.App.UI.Windows;
using NexusMods.App.UI.WorkspaceSystem;
using NexusMods.UI.Sdk.Icons;
using NexusMods.MnemonicDB.Abstractions;
using OneOf;
using OneOf.Types;
using ReactiveUI;
using System.Reactive;
using System.Reactive.Linq;
using DynamicData.Aggregation;
using NexusMods.Abstractions.Library;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Sdk.Settings;
using NexusMods.App.UI.Controls.MarkdownRenderer;
using NexusMods.App.UI.Controls.MiniGameWidget.ComingSoon;
using NexusMods.App.UI.Controls.MiniGameWidget.Standard;
using NexusMods.App.UI.Dialog;
using NexusMods.App.UI.Dialog.Enums;
using NexusMods.App.UI.Extensions;
using NexusMods.App.UI.Gog;
using NexusMods.App.UI.Overlays;
using NexusMods.App.UI.Pages.LibraryPage;
using NexusMods.App.UI.Settings;
using NexusMods.App.UI.Steam;
using NexusMods.Abstractions.Steam;
using NexusMods.Abstractions.GOG;
using NexusMods.Collections;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using NexusMods.UI.Sdk;
using NexusMods.UI.Sdk.Dialog;
using NexusMods.UI.Sdk.Dialog.Enums;
using GameInstallMetadata = NexusMods.Sdk.Games.GameInstallMetadata;

namespace NexusMods.App.UI.Pages.MyGames;

[UsedImplicitly]
public class MyGamesViewModel : APageViewModel<IMyGamesViewModel>, IMyGamesViewModel
{
    private const string TrelloPublicRoadmapUrl = "https://trello.com/b/gPzMuIr3/nexus-mods-app-roadmap";

    private readonly ILibraryService _libraryService;
    private readonly CollectionDownloader _collectionDownloader;
    private readonly IWindowManager _windowManager;
    private readonly IJobMonitor _jobMonitor;
    private readonly IOverlayController _overlayController;
    private readonly IConnection _connection;
    private readonly IServiceProvider _serviceProvider;
    private readonly ISynchronizerService _syncService;
    private readonly ILoadoutManager _loadoutManager;
    private readonly ILogger _logger;
    private readonly IGameRegistry _gameRegistry;
    private readonly IGameFolderService _gameFolderService;
    private readonly IAvaloniaInterop _avaloniaInterop;
    private readonly ExperimentalSettings _experimentalSettings;

    // The games shown as cards. A list that can change, because a game can be added from a folder while the page is open.
    private readonly SourceList<GameInstallation> _installations = new();

    private ReadOnlyObservableCollection<IViewModelInterface> _supportedGames = new([]);
    private ReadOnlyObservableCollection<IGameWidgetViewModel> _installedGames = new([]);

    public ReactiveCommand<Unit, Unit> OpenRoadmapCommand { get; }
    public ReactiveCommand<Unit, Unit> AddGameFromFolderCommand { get; }
    public ReadOnlyObservableCollection<IGameWidgetViewModel> InstalledGames => _installedGames;
    public ReadOnlyObservableCollection<IViewModelInterface> SupportedGames => _supportedGames;

    public MyGamesViewModel(
        IWindowManager windowManager,
        IServiceProvider serviceProvider,
        IConnection conn,
        ILogger<MyGamesViewModel> logger,
        IOverlayController overlayController,
        IOSInterop osInterop,
        ISynchronizerService syncService,
        IGameRegistry gameRegistry) : base(windowManager)
    {
        var settingsManager = serviceProvider.GetRequiredService<ISettingsManager>();
        var experimentalSettings = settingsManager.Get<ExperimentalSettings>();

        var libraryDataProviders = serviceProvider.GetServices<ILibraryDataProvider>().ToArray();

        _collectionDownloader = serviceProvider.GetRequiredService<CollectionDownloader>();
        _libraryService = serviceProvider.GetRequiredService<ILibraryService>();
        _jobMonitor = serviceProvider.GetRequiredService<IJobMonitor>();
        _overlayController = overlayController;
        _connection = conn;
        _loadoutManager = serviceProvider.GetRequiredService<ILoadoutManager>();
        _gameRegistry = gameRegistry;
        _gameFolderService = serviceProvider.GetRequiredService<IGameFolderService>();
        _avaloniaInterop = serviceProvider.GetRequiredService<IAvaloniaInterop>();
        _experimentalSettings = experimentalSettings;
        _logger = logger;

        TabTitle = Language.MyGames;
        TabIcon = IconValues.GamepadOutline;

        _serviceProvider = serviceProvider;
        _syncService = syncService;
        _windowManager = windowManager;

        OpenRoadmapCommand = ReactiveCommand.Create(() =>
        {
            var uri = new Uri(TrelloPublicRoadmapUrl);
            osInterop.OpenUri(uri);
        });

        AddGameFromFolderCommand = ReactiveCommand.CreateFromTask(AddGameFromFolder);

        this.WhenActivated(d =>
            {
                RefreshInstallations();

                _installations.Connect()
                    .Transform(installation =>
                        {
                            var vm = _serviceProvider.GetRequiredService<IGameWidgetViewModel>();
                            vm.Installation = installation;

                            vm.IsAddedFolder = _gameFolderService.IsAddedFolder(installation);
                            vm.ForgetFolderCommand = ReactiveCommand.CreateFromTask(async () => await ForgetFolder(installation));

                            vm.AddGameCommand = ReactiveCommand.CreateFromTask(async () => await RunForCard(installation, vm, "Couldn't add the game", () => AddGameHandler(installation, vm)));

                            vm.RemoveAllLoadoutsCommand = ReactiveCommand.CreateFromTask(async () =>
                            {
                                if (GetJobRunningForGameInstallation(installation).IsT2) return;

                                var filesToDelete = libraryDataProviders.SelectMany(dataProvider => dataProvider.GetAllFiles(installation.Game.GameId)).ToArray();
                                var totalSize = filesToDelete.Sum(static Size (file) => file.Size);

                                var collections = CollectionDownloader.GetCollections(conn.Db, installation.Game.NexusModsGameId.Value);

                                var overlay = new RemoveGameOverlayViewModel
                                {
                                    GameName = installation.Game.DisplayName,
                                    NumDownloads = filesToDelete.Length,
                                    SumDownloadsSize = totalSize,
                                    NumCollections = collections.Length,
                                };

                                var result = await overlayController.EnqueueAndWait(overlay);
                                if (!result.ShouldRemoveGame) return;

                                await RunForCard(installation, vm, "Couldn't remove the game", async () =>
                                {
                                    vm.State = GameWidgetState.RemovingGame;
                                    await Task.Run(async () => await RemoveGame(installation, shouldDeleteDownloads: result.ShouldDeleteDownloads, filesToDelete, collections));
                                    vm.State = GameWidgetState.DetectedGame;
                                });
                            });

                            vm.ViewGameCommand = ReactiveCommand.Create(() =>
                            {
                                NavigateToLoadoutLibrary(conn, installation);
                            });

                            vm.IsManagedObservable = Loadout.ObserveAll(conn)
                                .Filter(l => IsLoadoutOf(l, installation))
                                .Count()
                                .Select(c => c > 0);

                            var job = GetJobRunningForGameInstallation(installation);

                            // fixes when the page loads and a job is still running
                            vm.State = job.Value switch
                            {
                                CreateLoadoutJob _ => GameWidgetState.AddingGame,
                                UnmanageGameJob _ => GameWidgetState.RemovingGame,
                                _ => GameWidgetState.DetectedGame,
                            };

                            return vm;
                        }
                    )
                    .OnUI()
                    .Bind(out _installedGames)
                    .SubscribeWithErrorLogging()
                    .DisposeWith(d);

                var supportedGamesAsIGame = serviceProvider
                    .GetServices<IGameData>()
                    .Where(game =>
                    {
                        if (experimentalSettings.EnableAllGames) return true;
                        return experimentalSettings.SupportedGames.Contains(game.GameId);
                    })
                    .Cast<IGame>()
                    .Where(game => _installedGames.All(install => install.Installation?.GetGame().GameId != game.GameId)); // Exclude found games

                var miniGameWidgetViewModels = supportedGamesAsIGame
                    .Select(game =>
                        {
                            var vm = _serviceProvider.GetRequiredService<IMiniGameWidgetViewModel>();
                            vm.Game = game;
                            vm.Name = game.DisplayName;
                            // is this supported game installed?
                            vm.IsFound = _installedGames.Any(install => install.Installation?.GetGame().GameId == game.GameId);
                            vm.GameInstallations = _installedGames
                                .Where(install => install.Installation?.GetGame().GameId == game.GameId)
                                .Select(install => install.Installation)
                                .NotNull()
                                .ToArray();
                            return vm;
                        }
                    )
                    .OrderByDescending(vm => vm.IsFound)
                    .ToList();

                var comingSoonMiniGameWidget = _serviceProvider.GetRequiredService<IComingSoonMiniGameWidgetViewModel>();

                // create a new ReadOnlyObservableCollection from miniGameWidgetViewModels and comingSoonMiniGameWidget
                _supportedGames = new ReadOnlyObservableCollection<IViewModelInterface>(
                    new ObservableCollection<IViewModelInterface>(miniGameWidgetViewModels) {
                    // Add the coming soon widget to the end of the list
                    comingSoonMiniGameWidget,
                });
            }
        );
    }

    /// <summary>
    /// Whether it's a visible loadout of the installation. Loadouts of games that can't be found belong to none.
    /// </summary>
    private bool IsLoadoutOf(Loadout.ReadOnly loadout, GameInstallation installation)
    {
        return loadout.IsVisible() &&
               _gameRegistry.TryGetGameInstallation(loadout, out var found) &&
               found.Game.GameId == installation.Game.GameId &&
               found.LocatorResult.Store == installation.LocatorResult.Store;
    }

    /// <summary>
    /// Runs the operation. If it fails, the card goes back to the real state of the game, and the user is told why.
    /// </summary>
    private async Task RunForCard(GameInstallation installation, IGameWidgetViewModel vm, string failureTitle, Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to add or remove `{Game}`", installation.Game.DisplayName);

            var isManaged = Loadout.All(_connection.Db).Any(loadout => IsLoadoutOf(loadout, installation));
            vm.State = isManaged ? GameWidgetState.ManagedGame : GameWidgetState.DetectedGame;

            await ShowMessage(failureTitle, e.Message);
        }
    }

    private bool IsSupported(IGameData game)
    {
        return _experimentalSettings.EnableAllGames || _experimentalSettings.SupportedGames.Contains(game.GameId);
    }

    /// <summary>
    /// Makes the cards match the games the app knows now. Games that didn't change keep their card.
    /// </summary>
    private void RefreshInstallations()
    {
        var current = _gameRegistry.LocateGameInstallations().Where(installation => IsSupported(installation.Game)).ToArray();

        _installations.Edit(list =>
        {
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (!current.Contains(list[i])) list.RemoveAt(i);
            }

            foreach (var installation in current)
            {
                if (!list.Contains(installation)) list.Add(installation);
            }
        });
    }

    private async Task AddGameFromFolder()
    {
        var folder = await _avaloniaInterop.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose the folder the game is installed in",
            AllowMultiple = false,
        });
        if (folder is null) return;

        List<string> lines = [];
        var added = 0;
        try
        {
            var check = await Task.Run(() => _gameFolderService.Check(folder.Value));
            var candidates = check.Candidates.Where(candidate => IsSupported(candidate.Game)).ToArray();

            foreach (var candidate in candidates)
            {
                var name = candidate.Game.DisplayName;
                if (candidate.Existing is not null)
                {
                    lines.Add($"**{name}** in `{candidate.Path}` is already in your games.");
                    continue;
                }

                try
                {
                    var installation = await Task.Run(async () => await _gameFolderService.Add(candidate));
                    added++;

                    var store = installation.LocatorResult.Store;
                    var source = store == GameStore.ManuallyAdded
                        ? "The folder doesn’t say which store installed it, so the app can’t look up its version. When you add the game, you’ll be asked whether the folder is a fresh install."
                        : $"It is a {store} copy.";
                    lines.Add($"Found **{name}** in `{installation.LocatorResult.Path}`. {source}");
                }
                catch (GameFolderException e)
                {
                    lines.Add(e.Message);
                }
            }

            if (candidates.Length == 0)
            {
                var supported = _serviceProvider.GetServices<IGameData>().Where(IsSupported).Select(game => game.DisplayName).Order().ToArray();
                lines.Add($"We couldn’t find a supported game in `{folder.Value}`, in the folders above it, or in the folders directly inside it.");
                lines.Add($"Choose the folder the game is installed in. Supported: {string.Join(", ", supported)}.");
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to add a game from the folder `{Folder}`", folder.Value);
            lines.Add($"Something went wrong while checking `{folder.Value}`: {e.Message}");
        }

        RefreshInstallations();

        if (added > 0) lines.Add("It is now in your games. Press **Add game** on its card to start modding it.");
        await ShowMessage(added > 0 ? "Game found" : "No game added", string.Join("\n\n", lines));
    }

    private async Task ForgetFolder(GameInstallation installation)
    {
        try
        {
            await Task.Run(async () => await _gameFolderService.Forget(installation.LocatorResult.Path));
        }
        catch (GameFolderException e)
        {
            await ShowMessage("Can't forget this folder", e.Message);
        }

        RefreshInstallations();
    }

    private async Task ShowMessage(string title, string markdown)
    {
        var markdownVm = _serviceProvider.GetRequiredService<IMarkdownRendererViewModel>();
        markdownVm.Contents = markdown;

        var dialog = DialogFactory.CreateStandardDialog(
            title: title,
            new StandardDialogParameters { Markdown = markdownVm },
            buttonDefinitions: [new DialogButtonDefinition("OK", ButtonDefinitionId.Accept, ButtonAction.Accept, ButtonStyling.Primary)]
        );

        await _windowManager.ShowDialog(dialog, DialogWindowType.Modal);
    }

    private OneOf<None, CreateLoadoutJob, UnmanageGameJob> GetJobRunningForGameInstallation(GameInstallation installation)
    {
        foreach (var job in _jobMonitor.Jobs)
        {
            if (job.Status != JobStatus.Running) continue;

            if (job.Definition is CreateLoadoutJob createLoadoutJob && createLoadoutJob.Installation.Equals(installation)) return createLoadoutJob;
            if (job.Definition is UnmanageGameJob unmanageGameJob && unmanageGameJob.Installation.Equals(installation)) return unmanageGameJob;
        }

        return OneOf<None, CreateLoadoutJob, UnmanageGameJob>.FromT0(new None());
    }

    private async Task RemoveGame(GameInstallation installation, bool shouldDeleteDownloads, LibraryFile.ReadOnly[] filesToDelete, CollectionMetadata.ReadOnly[] collections)
    {
        await _syncService.UnManage(installation);

        if (!shouldDeleteDownloads) return;
        await _libraryService.RemoveLibraryItems(filesToDelete.Select(file => file.AsLibraryItem()));

        foreach (var collection in collections)
        {
            await _collectionDownloader.DeleteCollection(collection);
        }
    }
    
    private async Task AddGameHandler(GameInstallation installation, IGameWidgetViewModel vm)
    {
        if (GetJobRunningForGameInstallation(installation).IsT1) return;

        vm.State = GameWidgetState.AddingGame;

        // The file hash database is no longer updated, so a store patch released after it was built isn't in it.
        // Then the app can't tell genuine game files from anything else in the folder: ask the store, or the user.
        var isVersionKnown = await Task.Run(async () => await _loadoutManager.IsGameVersionKnown(installation));
        if (!isVersionKnown)
        {
            var storeCheck = await CheckGameFilesWithStore(installation);
            if (storeCheck == StoreCheckOutcome.Cancelled)
            {
                vm.State = GameWidgetState.DetectedGame;
                return;
            }

            // Files the store confirmed are as good as files from the hash database
            isVersionKnown = storeCheck == StoreCheckOutcome.Confirmed;
        }

        if (!isVersionKnown)
        {
            var (cancel, hasOtherFiles, freshInstall) = (ButtonDefinitionId.Cancel, ButtonDefinitionId.From("hasOtherFiles"), ButtonDefinitionId.Accept);
            var answer = await ShowUnknownGameVersionDialog(cancel, hasOtherFiles, freshInstall, installation);

            if (answer == freshInstall)
            {
                await Task.Run(async () => await _loadoutManager.RecordCurrentFilesAsGameFiles(installation));
            }
            else if (answer != hasOtherFiles)
            {
                vm.State = GameWidgetState.DetectedGame;
                return;
            }
        }

        var loadout = await Task.Run(async () => await ManageGame(installation));
        
        // Check if there are external changes
        var changeEntries = await GetExternalChangesItems(loadout);
        vm.State = GameWidgetState.ManagedGame;
        
        // Offer to clean them up
        if (changeEntries.Length > 0)
        {
            var (revert, doNothing, clean) = (ButtonDefinitionId.Cancel, ButtonDefinitionId.From("doNothing"), ButtonDefinitionId.Accept);
            var result = await ShowCleanGameFolderDialog(revert,
                doNothing,
                clean,
                changeEntries,
                installation,
                canClean: isVersionKnown
            );
            
            if (result == revert)
            {
                // Revert the loadout creation
                vm.State = GameWidgetState.RemovingGame;
                await Task.Run(async () => await _syncService.UnManage(installation, cleanGameFolder: false));
                vm.State = GameWidgetState.DetectedGame;
                
                return;
            }
            // Never clean on an unknown version: the files it would delete may be genuine game files
            if (result == clean && isVersionKnown)
            {
                vm.State = GameWidgetState.AddingGame;
                await CleanGameFolder(installation, loadout);
                vm.State = GameWidgetState.ManagedGame;
                
            }
            
            // do nothing, so keep the files
        }
        
        NavigateToLoadoutLibrary(_connection, installation);
    }
    
    private ValueTask<LoadoutItemWithTargetPath.ReadOnly[]> GetExternalChangesItems(Loadout.ReadOnly loadout)
    {
        var db = _connection.Db;
        if (!LoadoutOverridesGroup.FindByOverridesFor(db, loadout.Id).TryGetFirst(out var overrideGroup))
            return ValueTask.FromResult<LoadoutItemWithTargetPath.ReadOnly[]>([]);

        return ValueTask.FromResult(overrideGroup.AsLoadoutItemGroup().Children.OfTypeLoadoutItemWithTargetPath().ToArray());
    }
    
    private async Task<ButtonDefinitionId> ShowCleanGameFolderDialog(
        ButtonDefinitionId revert,
        ButtonDefinitionId doNothing,
        ButtonDefinitionId clean,
        LoadoutItemWithTargetPath.ReadOnly[] changeEntries,
        GameInstallation installation,
        bool canClean)
    {
        var markdownVm = _serviceProvider.GetRequiredService<IMarkdownRendererViewModel>();
        markdownVm.Contents = canClean
            ? $"""
            We found {changeEntries.Length} files in the game folder that aren’t part of a clean install. To avoid conflicts with mods, **we recommend starting with a clean folder**.
            #### Important
            If you keep existing files (not recommended):
            - The existing files will be placed in **External Changes**.
            - Files in External Changes **override any mods you install later**.
            - If you stop managing this game or uninstall the app, those **files will be permanently removed**.
            """
            : $"""
            We found {changeEntries.Length} files in the game folder that we can’t match to this version of the game. Because this game version isn’t in our list of known versions, some of them may be genuine game files, so we won’t offer to delete them.
            #### Important
            If you keep existing files:
            - The existing files will be placed in **External Changes**.
            - Files in External Changes **override any mods you install later**.
            - If you stop managing this game or uninstall the app, those **files will be permanently removed**.

            If this folder is really a fresh install, cancel, then add the game again and choose **It’s a fresh install**.
            """;

        DialogButtonDefinition[] buttons = canClean
            ?
            [
                new DialogButtonDefinition("Cancel", revert),
                new DialogButtonDefinition("Keep existing files", doNothing, ButtonAction.Reject),
                new DialogButtonDefinition("Clean folder", clean, ButtonAction.Accept, ButtonStyling.Primary),
            ]
            :
            [
                new DialogButtonDefinition("Cancel", revert),
                new DialogButtonDefinition("Keep existing files", doNothing, ButtonAction.Accept, ButtonStyling.Primary),
            ];

        var dialog = DialogFactory.CreateStandardDialog(
            title: canClean
                ? $"Your {installation.Game.DisplayName} folder isn't a clean install"
                : $"Some files in your {installation.Game.DisplayName} folder aren't recognised",
            new StandardDialogParameters()
            {
                Markdown = markdownVm,
            },
            buttonDefinitions: buttons
        );
        
        return (await _windowManager.ShowDialog(dialog, DialogWindowType.Modal)).ButtonId;
    }

    private enum StoreCheckOutcome { NotChecked, Confirmed, Cancelled }

    /// <summary>
    /// Asks the game store which files belong to the installed version, signing in first if the user agrees.
    /// </summary>
    private async Task<StoreCheckOutcome> CheckGameFilesWithStore(GameInstallation installation)
    {
        var verifier = _serviceProvider.GetServices<IStoreGameFileVerifier>().FirstOrDefault(v => v.Supports(installation));
        if (verifier is null) return StoreCheckOutcome.NotChecked;

        var store = installation.LocatorResult.Store;

        // One Steam sign-in is shared by every Steam game; it is also shown in the top bar.
        var steamAccount = store == GameStore.Steam ? _serviceProvider.GetService<ISteamAccount>() : null;
        var isSignedIn = steamAccount is not null ? steamAccount.Current.IsUsable : await verifier.IsSignedIn();
        var signInFirst = false;

        if (!isSignedIn)
        {
            var (cancel, notNow, signIn) = (ButtonDefinitionId.Cancel, ButtonDefinitionId.From("notNow"), ButtonDefinitionId.Accept);

            var signInNeeded = steamAccount?.Current is { IsSignedIn: true } or { NeedsSignIn: true }
                ? $"Your {store} sign-in has expired, so this needs you to sign in to {store} again by scanning a QR code with the {store} mobile app."
                : $"This needs you to sign in to {store} once by scanning a QR code with the {store} mobile app.";

            var sharedSignIn = steamAccount is not null
                ? $"\n\nThe sign-in is shared by all your {store} games. You can sign in or out at any time from the {store} button in the top bar."
                : "";

            var markdownVm = _serviceProvider.GetRequiredService<IMarkdownRendererViewModel>();
            markdownVm.Contents = $"""
                Your copy of {installation.Game.DisplayName} is a version that isn’t in our list of known game versions, usually because {store} updated the game after the list was last made.

                We can ask {store} for the list of files in your version, so we know exactly which files are original. {signInNeeded} Later {store} updates are then checked automatically.{sharedSignIn}
                """;

            var dialog = DialogFactory.CreateStandardDialog(
                title: $"Check your {installation.Game.DisplayName} files with {store}?",
                new StandardDialogParameters { Markdown = markdownVm },
                buttonDefinitions:
                [
                    new DialogButtonDefinition("Cancel", cancel),
                    new DialogButtonDefinition("Not now", notNow, ButtonAction.Reject),
                    new DialogButtonDefinition($"Sign in to {store}", signIn, ButtonAction.Accept, ButtonStyling.Primary),
                ]
            );

            var answer = (await _windowManager.ShowDialog(dialog, DialogWindowType.Modal)).ButtonId;
            if (answer == notNow) return StoreCheckOutcome.NotChecked;
            if (answer != signIn) return StoreCheckOutcome.Cancelled;
            signInFirst = steamAccount is not null;
        }

        using var signInCancellation = new CancellationTokenSource();
        SteamQrCodeAuthHandler.BeginSignIn(_serviceProvider, signInCancellation);

        try
        {
            if (signInFirst) await Task.Run(async () => await steamAccount!.SignInAsync(signInCancellation.Token));

            StoreGameFileVerification result;
            try
            {
                result = await Task.Run(async () => await verifier.VerifyAndRecord(installation, cancellationToken: signInCancellation.Token));
            }
            catch (StoreSignInRequiredException) when (store == GameStore.GOG && _serviceProvider.GetService<IGogAccount>() is not null)
            {
                // GOG lists the files of most games to anyone, so the user is only asked when GOG refuses
                var gogSignIn = await SignInToGogToListFiles(installation);
                if (gogSignIn != StoreCheckOutcome.Confirmed) return gogSignIn;

                // once: if GOG still refuses, the user is told why below
                result = await Task.Run(async () => await verifier.VerifyAndRecord(installation, cancellationToken: signInCancellation.Token));
            }

            return result.MatchingFiles > 0 ? StoreCheckOutcome.Confirmed : StoreCheckOutcome.NotChecked;
        }
        catch (OperationCanceledException)
        {
            return StoreCheckOutcome.NotChecked;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to check the files of {Game} with {Store}", installation.Game.DisplayName, store);

            var markdownVm = _serviceProvider.GetRequiredService<IMarkdownRendererViewModel>();
            markdownVm.Contents = $"""
                We couldn’t get the list of files from {store}: {e.Message}

                Next, you can tell us whether the folder is a fresh install instead.
                """;
            var dialog = DialogFactory.CreateStandardDialog(
                title: $"Couldn't check with {store}",
                new StandardDialogParameters { Markdown = markdownVm },
                buttonDefinitions: [new DialogButtonDefinition("OK", ButtonDefinitionId.Accept, ButtonAction.Accept, ButtonStyling.Primary)]
            );
            await _windowManager.ShowDialog(dialog, DialogWindowType.Modal);
            return StoreCheckOutcome.NotChecked;
        }
    }

    /// <summary>
    /// Asks whether to sign in to GOG, and signs in. <see cref="StoreCheckOutcome.Confirmed"/> means signed in.
    /// </summary>
    private async Task<StoreCheckOutcome> SignInToGogToListFiles(GameInstallation installation)
    {
        var gogAccount = _serviceProvider.GetRequiredService<IGogAccount>();
        var flow = new GogSignInFlow(gogAccount, _serviceProvider, _logger, _windowManager.ShowDialog);

        var (notNow, signIn) = (ButtonDefinitionId.From("notNow"), ButtonDefinitionId.Accept);
        var answer = await flow.ShowDialog(
            GogAccountText.SignInToListFilesTitle(installation.Game.DisplayName),
            GogAccountText.SignInToListFilesMarkdown(installation.Game.DisplayName),
            new DialogButtonDefinition(GogAccountText.NotNow, notNow, ButtonAction.Reject),
            new DialogButtonDefinition(GogAccountText.SignIn, signIn, ButtonAction.Accept, ButtonStyling.Primary)
        );

        if (answer == notNow) return StoreCheckOutcome.NotChecked;
        if (answer != signIn) return StoreCheckOutcome.Cancelled;

        return await flow.SignIn() is null ? StoreCheckOutcome.NotChecked : StoreCheckOutcome.Confirmed;
    }

    private async Task<ButtonDefinitionId> ShowUnknownGameVersionDialog(
        ButtonDefinitionId cancel,
        ButtonDefinitionId hasOtherFiles,
        ButtonDefinitionId freshInstall,
        GameInstallation installation)
    {
        var gameName = installation.Game.DisplayName;
        var store = installation.LocatorResult.Store;

        var markdownVm = _serviceProvider.GetRequiredService<IMarkdownRendererViewModel>();
        markdownVm.Contents = $"""
            Your copy of {gameName} is a version that isn’t in our list of known game versions, usually because {store} updated the game after the list was last made. Without it, we can’t tell which files in the game folder came from {store}.
            #### Is this a fresh install?
            - Choose **It’s a fresh install** if you just installed or verified the game in {store} and haven’t added mods or other files to the folder yourself. Everything in the folder is then treated as original game files.
            - Choose **I’ve added files** if you have. Files we can’t match go into **External Changes**. Nothing is deleted.
            """;

        var dialog = DialogFactory.CreateStandardDialog(
            title: $"We don't recognise this version of {gameName}",
            new StandardDialogParameters()
            {
                Markdown = markdownVm,
            },
            buttonDefinitions:
            [
                new DialogButtonDefinition("Cancel", cancel),
                new DialogButtonDefinition("I've added files", hasOtherFiles, ButtonAction.Reject),
                new DialogButtonDefinition("It's a fresh install", freshInstall, ButtonAction.Accept, ButtonStyling.Primary),
            ]
        );

        return (await _windowManager.ShowDialog(dialog, DialogWindowType.Modal)).ButtonId;
    }
    
    private async Task CleanGameFolder(GameInstallation installation, Loadout.ReadOnly loadout)
    {
        var db = _connection.Db;
        var tx = _connection.BeginTransaction();
        var changeEntries = await GetExternalChangesItems(loadout.Rebase()); 
        
        // Remove items from External Changes mod
        foreach (var entry in changeEntries)
        {
            tx.Delete(entry.Id, recursive: false);
        }
        await tx.Commit();

        loadout = loadout.Rebase();
        var game = installation.GetGame();
        var syncer = game.Synchronizer;
        
        // Apply clean state to game folder
        await syncer.Synchronize(Loadout.Load(db, loadout));
    }

    private async Task<Loadout.ReadOnly> ManageGame(GameInstallation installation)
    {
        return await _loadoutManager.CreateLoadout(installation);
    }

    private Optional<LoadoutId> GetLoadout(IConnection conn, GameInstallation installation)
    {
        if (!_gameRegistry.TryGetMetadata(installation, out var metadata)) return Optional<LoadoutId>.None;
        if (metadata.Contains(GameInstallMetadata.LastSyncedLoadout))
        {
            return metadata.LastSyncedLoadout.LoadoutId;
        }

        // no applied loadout, return the first one
        var loadout = Loadout.All(conn.Db).FirstOrOptional(loadout => IsLoadoutOf(loadout, installation));
        return loadout.HasValue ? loadout.Value.LoadoutId : Optional<LoadoutId>.None;
    }
    
    private void NavigateToLoadoutLibrary(IConnection conn, GameInstallation installation)
    {
        var fistLoadout = GetLoadout(conn, installation);
        if (!fistLoadout.HasValue) return;
        var loadoutId = fistLoadout.Value;
        Dispatcher.UIThread.Invoke(() =>
            {
                var workspaceController = _windowManager.ActiveWorkspaceController;
                
                workspaceController.ChangeOrCreateWorkspaceByContext(
                    context => context.LoadoutId == loadoutId,
                    () => new PageData
                    {
                        FactoryId = LibraryPageFactory.StaticId,
                        Context = new LibraryPageContext()
                        {
                            LoadoutId = loadoutId,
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
}
