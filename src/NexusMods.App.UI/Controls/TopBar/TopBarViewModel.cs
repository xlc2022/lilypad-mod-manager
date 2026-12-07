using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DynamicData.Kernel;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.GOG;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Abstractions.Steam;
using NexusMods.Sdk.Settings;
using NexusMods.Abstractions.Telemetry;
using NexusMods.App.UI.Controls.MarkdownRenderer;
using NexusMods.App.UI.Controls.Navigation;
using NexusMods.App.UI.Dialog;
using NexusMods.App.UI.Dialog.Enums;
using NexusMods.App.UI.Gog;
using NexusMods.App.UI.Overlays;
using NexusMods.App.UI.Pages.Changelog;
using NexusMods.App.UI.Pages.Settings;
using NexusMods.App.UI.Resources;
using NexusMods.App.UI.Steam;
using NexusMods.App.UI.Windows;
using NexusMods.App.UI.WorkspaceSystem;
using NexusMods.CrossPlatform;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Telemetry;
using NexusMods.UI.Sdk;
using NexusMods.UI.Sdk.Dialog;
using NexusMods.UI.Sdk.Dialog.Enums;
using R3;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using ReactiveCommand = ReactiveUI.ReactiveCommand;
using Unit = System.Reactive.Unit;

namespace NexusMods.App.UI.Controls.TopBar;

[UsedImplicitly(ImplicitUseKindFlags.InstantiatedNoFixedConstructorSignature)]
public class TopBarViewModel : AViewModel<ITopBarViewModel>, ITopBarViewModel
{
    private readonly ILoginManager _loginManager;
    private readonly ILogger<TopBarViewModel> _logger;
    private readonly IWindowNotificationService _notificationService;
    private readonly IServiceProvider _serviceProvider;
    private readonly IWindowManager _windowManager;
    private readonly ISteamAccount? _steamAccount;
    private readonly IGogAccount? _gogAccount;

    [Reactive] public string ActiveWorkspaceTitle { get; [UsedImplicitly] set; } = string.Empty;
    [Reactive] public string ActiveWorkspaceSubtitle { get; [UsedImplicitly] set; } = string.Empty;

    public ReactiveUI.ReactiveCommand<NavigationInformation, Unit> OpenSettingsCommand { get; }

    public ReactiveUI.ReactiveCommand<NavigationInformation, Unit> ViewChangelogCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> ViewAppLogsCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> ShowWelcomeMessageCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenDiscordCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenForumsCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenGitHubCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenStatusPageCommand { get; }
    public R3.ReactiveCommand<R3.Unit, R3.Unit> LoginCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> LogoutCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenNexusModsProfileCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenNexusModsPremiumCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenNexusModsAccountSettingsCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> NewTabCommand { get; }

    [Reactive] public bool IsLoggedIn { get; [UsedImplicitly] set; }
    [Reactive] public UserRole UserRole { get; [UsedImplicitly] set; }

    [Reactive] public IImage? Avatar { get; private set; }

    [Reactive] public string? Username { get; set; } = string.Empty;

    [Reactive] public IAddPanelDropDownViewModel AddPanelDropDownViewModel { get; set; } = null!;

    [Reactive] public IPanelTabViewModel? SelectedTab { get; set; }

    public bool IsSteamAvailable => _steamAccount is not null;
    [Reactive] public SteamAccountState SteamAccount { get; private set; } = SteamAccountState.SignedOut;
    [Reactive] public SteamAccountStatus SteamStatus { get; private set; } = SteamAccountStatus.SignedOut;
    public R3.ReactiveCommand<R3.Unit> SteamSignInCommand { get; }
    public R3.ReactiveCommand<R3.Unit> SteamSignOutCommand { get; }
    public R3.ReactiveCommand<R3.Unit> SteamAboutCommand { get; }

    public bool IsGogAvailable => _gogAccount is not null;
    [Reactive] public GogAccountState GogAccount { get; private set; } = GogAccountState.SignedOut;
    [Reactive] public GogAccountStatus GogStatus { get; private set; } = GogAccountStatus.SignedOut;
    public R3.ReactiveCommand<R3.Unit> GogSignInCommand { get; }
    public R3.ReactiveCommand<R3.Unit> GogSignOutCommand { get; }
    public R3.ReactiveCommand<R3.Unit> GogAboutCommand { get; }

    public TopBarViewModel(
        IServiceProvider serviceProvider,
        ILogger<TopBarViewModel> logger,
        ILoginManager loginManager,
        IWindowManager windowManager,
        IOverlayController overlayController,
        IOSInterop osInterop,
        ISettingsManager settingsManager,
        IFileSystem fileSystem,
        IWindowNotificationService notificationService)
    {
        _logger = logger;
        _loginManager = loginManager;
        _notificationService = notificationService;
        _serviceProvider = serviceProvider;
        _windowManager = windowManager;

        // The Steam sign-in is optional: without it the Steam button is hidden.
        _steamAccount = serviceProvider.GetService<ISteamAccount>();
        if (_steamAccount is not null) SetSteamAccount(_steamAccount.Current);

        // Drop: a second click while a sign-in or a dialog is open does nothing
        SteamSignInCommand = new R3.ReactiveCommand<R3.Unit>(async (_, _) => await SignInToSteam(), AwaitOperation.Drop);
        SteamSignOutCommand = new R3.ReactiveCommand<R3.Unit>(async (_, _) => await SignOutOfSteam(), AwaitOperation.Drop);
        SteamAboutCommand = new R3.ReactiveCommand<R3.Unit>(async (_, _) => await ShowAboutSteamSignIn(), AwaitOperation.Drop);

        // The GOG sign-in is optional too: without it the GOG button is hidden.
        _gogAccount = serviceProvider.GetService<IGogAccount>();
        if (_gogAccount is not null) SetGogAccount(_gogAccount.Current);

        GogSignInCommand = new R3.ReactiveCommand<R3.Unit>(async (_, _) => await SignInToGog(), AwaitOperation.Drop);
        GogSignOutCommand = new R3.ReactiveCommand<R3.Unit>(async (_, _) => await SignOutOfGog(), AwaitOperation.Drop);
        GogAboutCommand = new R3.ReactiveCommand<R3.Unit>(async (_, _) => await ShowAboutGogSignIn(), AwaitOperation.Drop);

        var workspaceController = windowManager.ActiveWorkspaceController;

        OpenSettingsCommand = ReactiveCommand.Create<NavigationInformation>(info =>
            {
                var page = new PageData
                {
                    Context = new SettingsPageContext(),
                    FactoryId = SettingsPageFactory.StaticId,
                };

                var behavior = workspaceController.GetOpenPageBehavior(page, info);
                var workspace = workspaceController.ChangeOrCreateWorkspaceByContext<HomeContext>(() => page);
                workspaceController.OpenPage(workspace.Id, page, behavior);
            }
        );

        ViewChangelogCommand = ReactiveCommand.Create<NavigationInformation>(info =>
            {
                var page = new PageData
                {
                    Context = new ChangelogPageContext
                    {
                        TargetVersion = null,
                    },
                    FactoryId = ChangelogPageFactory.StaticId,
                };

                var behavior = workspaceController.GetOpenPageBehavior(page, info);
                workspaceController.OpenPage(workspaceController.ActiveWorkspace.Id, page, behavior);

                Tracking.AddEvent(Events.Help.ViewChangelog, metadata: new EventMetadata(name: null));
            }
        );

        ViewAppLogsCommand = ReactiveCommand.Create(() =>
        {
            var loggingSettings = settingsManager.Get<LoggingSettings>();
            var logPath = loggingSettings.MainProcessLogFilePath.ToPath(fileSystem);
            osInterop.OpenFileInDirectory(logPath);

            Tracking.AddEvent(Events.Help.ViewAppLogs, metadata: new EventMetadata(name: null));
        });

        ShowWelcomeMessageCommand = ReactiveCommand.Create(() =>
        {
            var welcomeOverlayViewModel = serviceProvider.GetRequiredService<IWelcomeOverlayViewModel>();
            overlayController.Enqueue(welcomeOverlayViewModel);

            Tracking.AddEvent(Events.Help.GiveFeedback, metadata: new EventMetadata(name: null));
        });

        var canLogin = this.WhenAnyValue(x => x.IsLoggedIn).Select(isLoggedIn => !isLoggedIn).ToObservable();
        LoginCommand = canLogin.ToReactiveCommand<R3.Unit, R3.Unit>(async (_, _) =>
            {
                await Login();
                return R3.Unit.Default;
            }, awaitOperation: AwaitOperation.Parallel, configureAwait: false
        );

        var canLogout = this.WhenAnyValue(x => x.IsLoggedIn);
        LogoutCommand = ReactiveCommand.CreateFromTask(Logout, canLogout);

        OpenNexusModsProfileCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            var userInfo = await _loginManager.GetUserInfoAsync();
            if (userInfo is null) return;

            var uri = NexusModsUrlBuilder.GetProfileUri(userInfo.UserId);
            osInterop.OpenUri(uri);
        });

        NewTabCommand = ReactiveCommand.Create(() =>
            {
                var workspaceId = workspaceController.ActiveWorkspaceId;
                var panelId = workspaceController.ActiveWorkspace.SelectedPanel.Id;

                workspaceController.OpenPage(workspaceId,
                    Optional<PageData>.None,
                    new OpenPageBehavior.NewTab(panelId)
                );
            }
        );

        OpenNexusModsAccountSettingsCommand = ReactiveCommand.Create(() => osInterop.OpenUri(NexusModsUrlBuilder.UserSettingsUri));
        OpenNexusModsPremiumCommand = ReactiveCommand.Create( () => osInterop.OpenUri(NexusModsUrlBuilder.UpgradeToPremiumUri));
        OpenDiscordCommand = ReactiveCommand.Create( () => osInterop.OpenUri(ConstantLinks.DiscordUri));
        OpenForumsCommand = ReactiveCommand.Create( () => osInterop.OpenUri(ConstantLinks.ForumsUri));
        OpenGitHubCommand = ReactiveCommand.Create( () => osInterop.OpenUri(ConstantLinks.GitHubUri));
        OpenStatusPageCommand = ReactiveCommand.Create(() => osInterop.OpenUri(ConstantLinks.StatusPageUri));

        this.WhenActivated(d =>
            {
                _loginManager.AvatarObservable
                    .SelectMany(LoadImage)
                    .OnUI()
                    .SubscribeWithErrorLogging(image => Avatar = image)
                    .DisposeWith(d);

                _loginManager.IsLoggedInObservable
                    .OnUI()
                    .BindToVM(this, vm => vm.IsLoggedIn)
                    .DisposeWith(d);

                _loginManager.UserRoleObservable
                    .OnUI()
                    .BindToVM(this, vm => vm.UserRole)
                    .DisposeWith(d);

                _loginManager.UserInfoObservable
                    .Select(u => u?.Name)
                    .ObserveOnUIThreadDispatcher()
                    .Subscribe(name => Username = name ?? "");

                if (_steamAccount is not null)
                {
                    // changes can arrive on any thread
                    _steamAccount.State
                        .ObserveOnUIThreadDispatcher()
                        .Subscribe(SetSteamAccount)
                        .DisposeWith(d);

                    // a sign-in can run out while the app is open, without a change from Steam
                    R3.Observable.Interval(TimeSpan.FromMinutes(5))
                        .ObserveOnUIThreadDispatcher()
                        .Subscribe(_ => SteamStatus = SteamAccountText.GetStatus(SteamAccount))
                        .DisposeWith(d);
                }

                if (_gogAccount is not null)
                {
                    // changes can arrive on any thread
                    _gogAccount.State
                        .ObserveOnUIThreadDispatcher()
                        .Subscribe(SetGogAccount)
                        .DisposeWith(d);
                }

                workspaceController.WhenAnyValue(controller => controller.ActiveWorkspace.Title)
                    .BindToVM(this, vm => vm.ActiveWorkspaceTitle)
                    .DisposeWith(d);

                workspaceController.WhenAnyValue(controller => controller.ActiveWorkspace.Subtitle)
                    .BindToVM(this, vm => vm.ActiveWorkspaceSubtitle)
                    .DisposeWith(d);

                workspaceController.WhenAnyValue(controller => controller.ActiveWorkspace.SelectedTab)
                    .BindToVM(this, vm => vm.SelectedTab)
                    .DisposeWith(d);
            }
        );
    }

    private async Task<IImage?> LoadImage(Uri? uri)
    {
        if (uri is null) return null;

        try
        {
            var client = new HttpClient();
            var stream = await client.GetByteArrayAsync(uri);
            return new Bitmap(new MemoryStream(stream));
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to load image: {Uri}", uri);
            return null;
        }
    }

    private async Task Login()
    {
        _logger.LogInformation("Logging into Nexus Mods");
        await _loginManager.LoginAsync();
        
        if (await _loginManager.GetIsUserLoggedInAsync())
            _notificationService.ShowToast(Language.ToastNotification_Signed_in_successfully, ToastNotificationVariant.Success);
            
    }

    private async Task Logout()
    {
        _logger.LogInformation("Logging out of Nexus Mods");
        await _loginManager.Logout();
    }

    private void SetSteamAccount(SteamAccountState state)
    {
        SteamAccount = state;
        SteamStatus = SteamAccountText.GetStatus(state);
    }

    private async Task SignInToSteam()
    {
        if (_steamAccount is null) return;

        while (true)
        {
            string? reason;

            // closing the QR code window cancels this
            using var signIn = new CancellationTokenSource();
            SteamQrCodeAuthHandler.BeginSignIn(_serviceProvider, signIn);

            try
            {
                _logger.LogInformation("Signing in to Steam");
                var state = await Task.Run(async () => await _steamAccount.SignInAsync(signIn.Token));
                _notificationService.ShowToast(SteamAccountText.SignedInToast(state.AccountName), ToastNotificationVariant.Success);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SteamAccountException e)
            {
                _logger.LogWarning(e, "Failed to sign in to Steam");
                reason = e.Message;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unexpected error while signing in to Steam");
                reason = null;
            }

            var tryAgain = await ShowSteamDialog(
                SteamAccountText.SignInFailedTitle,
                SteamAccountText.SignInFailedMarkdown(reason),
                new DialogButtonDefinition(SteamAccountText.Close, ButtonDefinitionId.Close, ButtonAction.Reject),
                new DialogButtonDefinition(SteamAccountText.TryAgain, ButtonDefinitionId.Accept, ButtonAction.Accept, ButtonStyling.Primary)
            );
            if (tryAgain != ButtonDefinitionId.Accept) return;
        }
    }

    private async Task SignOutOfSteam()
    {
        if (_steamAccount is null) return;

        var answer = await ShowSteamDialog(
            SteamAccountText.SignOutTitle,
            SteamAccountText.SignOutBody,
            new DialogButtonDefinition(SteamAccountText.SignOutCancel, ButtonDefinitionId.Cancel, ButtonAction.Reject),
            new DialogButtonDefinition(SteamAccountText.SignOutConfirm, ButtonDefinitionId.Accept, ButtonAction.Accept, ButtonStyling.Primary)
        );
        if (answer != ButtonDefinitionId.Accept) return;

        try
        {
            _logger.LogInformation("Signing out of Steam");
            await Task.Run(async () => await _steamAccount.SignOutAsync());
            _notificationService.ShowToast(SteamAccountText.SignedOutToast, ToastNotificationVariant.Success);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to sign out of Steam");
            _notificationService.ShowToast(SteamAccountText.SignOutFailedToast, ToastNotificationVariant.Failure);
        }
    }

    private async Task ShowAboutSteamSignIn()
    {
        if (_steamAccount is null) return;

        var status = SteamAccountText.GetStatus(SteamAccount);
        var markdown = SteamAccountText.AboutMarkdown(status, SteamAccount);

        if (status == SteamAccountStatus.SignedIn)
        {
            await ShowSteamDialog(
                SteamAccountText.AboutTitle,
                markdown,
                new DialogButtonDefinition(SteamAccountText.Close, ButtonDefinitionId.Close, ButtonAction.Accept, ButtonStyling.Primary)
            );
            return;
        }

        var answer = await ShowSteamDialog(
            SteamAccountText.AboutTitle,
            markdown,
            new DialogButtonDefinition(SteamAccountText.Close, ButtonDefinitionId.Close, ButtonAction.Reject),
            new DialogButtonDefinition(
                status == SteamAccountStatus.NeedsSignIn ? SteamAccountText.SignInAgain : SteamAccountText.SignIn,
                ButtonDefinitionId.Accept,
                ButtonAction.Accept,
                ButtonStyling.Primary
            )
        );
        if (answer == ButtonDefinitionId.Accept) await SignInToSteam();
    }

    private async Task<ButtonDefinitionId> ShowSteamDialog(string title, string markdown, params DialogButtonDefinition[] buttons)
    {
        var markdownVm = _serviceProvider.GetRequiredService<IMarkdownRendererViewModel>();
        markdownVm.Contents = markdown;

        var dialog = DialogFactory.CreateStandardDialog(
            title: title,
            new StandardDialogParameters { Markdown = markdownVm },
            buttonDefinitions: buttons
        );

        return (await _windowManager.ShowDialog(dialog, DialogWindowType.Modal)).ButtonId;
    }

    private void SetGogAccount(GogAccountState state)
    {
        GogAccount = state;
        GogStatus = GogAccountText.GetStatus(state);
    }

    private GogSignInFlow CreateGogSignInFlow() => new(_gogAccount!, _serviceProvider, _logger, _windowManager.ShowDialog);

    private async Task SignInToGog()
    {
        if (_gogAccount is null) return;

        var state = await CreateGogSignInFlow().SignIn();
        if (state is not null) _notificationService.ShowToast(GogAccountText.SignedInToast(state.UserName), ToastNotificationVariant.Success);
    }

    private async Task SignOutOfGog()
    {
        if (_gogAccount is null) return;

        var answer = await CreateGogSignInFlow().ShowDialog(
            GogAccountText.SignOutTitle,
            GogAccountText.SignOutBody,
            new DialogButtonDefinition(GogAccountText.SignOutCancel, ButtonDefinitionId.Cancel, ButtonAction.Reject),
            new DialogButtonDefinition(GogAccountText.SignOutConfirm, ButtonDefinitionId.Accept, ButtonAction.Accept, ButtonStyling.Primary)
        );
        if (answer != ButtonDefinitionId.Accept) return;

        try
        {
            _logger.LogInformation("Signing out of GOG");
            await Task.Run(async () => await _gogAccount.SignOutAsync());
            _notificationService.ShowToast(GogAccountText.SignedOutToast, ToastNotificationVariant.Success);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to sign out of GOG");
            _notificationService.ShowToast(GogAccountText.SignOutFailedToast, ToastNotificationVariant.Failure);
        }
    }

    private async Task ShowAboutGogSignIn()
    {
        if (_gogAccount is null) return;

        var flow = CreateGogSignInFlow();
        var status = GogAccountText.GetStatus(GogAccount);
        var markdown = GogAccountText.AboutMarkdown(status, GogAccount);

        if (status == GogAccountStatus.SignedIn)
        {
            await flow.ShowDialog(
                GogAccountText.AboutTitle,
                markdown,
                new DialogButtonDefinition(GogAccountText.Close, ButtonDefinitionId.Close, ButtonAction.Accept, ButtonStyling.Primary)
            );
            return;
        }

        var answer = await flow.ShowDialog(
            GogAccountText.AboutTitle,
            markdown,
            new DialogButtonDefinition(GogAccountText.Close, ButtonDefinitionId.Close, ButtonAction.Reject),
            new DialogButtonDefinition(
                status == GogAccountStatus.NeedsSignIn ? GogAccountText.SignInAgain : GogAccountText.SignIn,
                ButtonDefinitionId.Accept,
                ButtonAction.Accept,
                ButtonStyling.Primary
            )
        );
        if (answer == ButtonDefinitionId.Accept) await SignInToGog();
    }
}
