using System.Reactive;
using Avalonia.Media;
using NexusMods.Abstractions.GOG;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Abstractions.Steam;
using NexusMods.App.UI.Controls.Navigation;
using NexusMods.App.UI.Gog;
using NexusMods.App.UI.Steam;
using NexusMods.App.UI.WorkspaceSystem;
using NexusMods.UI.Sdk;
using ReactiveUI;

namespace NexusMods.App.UI.Controls.TopBar;

public interface ITopBarViewModel : IViewModelInterface
{
    public string ActiveWorkspaceTitle { get; }

    public string ActiveWorkspaceSubtitle { get; }

    public ReactiveCommand<NavigationInformation, Unit> OpenSettingsCommand { get; }

    public ReactiveCommand<NavigationInformation, Unit> ViewChangelogCommand { get; }
    public ReactiveCommand<Unit, Unit> ViewAppLogsCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowWelcomeMessageCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenDiscordCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenForumsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenGitHubCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenStatusPageCommand { get; }

    public R3.ReactiveCommand<R3.Unit, R3.Unit> LoginCommand { get; }
    public ReactiveCommand<Unit, Unit> LogoutCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenNexusModsProfileCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenNexusModsPremiumCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenNexusModsAccountSettingsCommand { get; }
    public ReactiveCommand<Unit, Unit> NewTabCommand { get; }

    public bool IsLoggedIn { get; }
    public UserRole UserRole { get; }
    public IImage? Avatar { get; }
    public string? Username { get; }

    /// <summary>
    /// False when this build has no Steam sign-in; the Steam button is then hidden.
    /// </summary>
    public bool IsSteamAvailable { get; }

    /// <summary>
    /// The Steam sign-in, shared by every Steam game.
    /// </summary>
    public SteamAccountState SteamAccount { get; }

    /// <summary>
    /// What to show for <see cref="SteamAccount"/>. Changes by itself when the sign-in expires.
    /// </summary>
    public SteamAccountStatus SteamStatus { get; }

    public R3.ReactiveCommand<R3.Unit> SteamSignInCommand { get; }
    public R3.ReactiveCommand<R3.Unit> SteamSignOutCommand { get; }
    public R3.ReactiveCommand<R3.Unit> SteamAboutCommand { get; }

    /// <summary>
    /// False when this build has no GOG sign-in; the GOG button is then hidden.
    /// </summary>
    public bool IsGogAvailable { get; }

    /// <summary>
    /// The GOG sign-in, shared by every GOG game.
    /// </summary>
    public GogAccountState GogAccount { get; }

    /// <summary>
    /// What to show for <see cref="GogAccount"/>.
    /// </summary>
    public GogAccountStatus GogStatus { get; }

    public R3.ReactiveCommand<R3.Unit> GogSignInCommand { get; }
    public R3.ReactiveCommand<R3.Unit> GogSignOutCommand { get; }
    public R3.ReactiveCommand<R3.Unit> GogAboutCommand { get; }

    public IAddPanelDropDownViewModel AddPanelDropDownViewModel { get; set; }
    
    public IPanelTabViewModel? SelectedTab { get; set; }
}
