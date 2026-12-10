using NexusMods.App.UI.Overlays;
using NexusMods.App.UI.Resources;
using R3;
using ReactiveUI.Fody.Helpers;

namespace NexusMods.App.UI.Pages.MyLoadouts.GameLoadoutsSectionEntry;

/// <summary>
/// A progress overlay shown while <see cref="NexusMods.Collections.Portability.LoadoutImporter.Import"/> runs.
/// The import can take minutes (downloading the setup's mods, extracting the package, writing the loadout),
/// and the user can cancel it: <see cref="CancellationToken"/> is handed to the importer, which stops at its
/// next checkpoint. Nothing is written until every file is in place, so a cancelled import leaves no loadout.
/// </summary>
public interface ILoadoutImportProgressOverlayViewModel : IOverlayViewModel
{
    /// <summary>What the import is doing, phrased for the user.</summary>
    string Description { get; }

    /// <summary>Cancelled when the user presses Cancel; passed to the importer.</summary>
    CancellationToken CancellationToken { get; }

    /// <summary>Whether Cancel was pressed and the import is winding down.</summary>
    bool IsCancelling { get; }

    ReactiveCommand CommandCancel { get; }
}

public class LoadoutImportProgressOverlayDesignViewModel : AOverlayViewModel<ILoadoutImportProgressOverlayViewModel>, ILoadoutImportProgressOverlayViewModel
{
    public string Description => "Importing “Night City playthrough”. Its mods are downloaded and the loadout is created; this can take a few minutes.";
    public CancellationToken CancellationToken => System.Threading.CancellationToken.None;
    public bool IsCancelling => false;
    public ReactiveCommand CommandCancel { get; } = new();
}

public class LoadoutImportProgressOverlayViewModel : AOverlayViewModel<ILoadoutImportProgressOverlayViewModel>, ILoadoutImportProgressOverlayViewModel
{
    private readonly CancellationTokenSource _cancellationTokenSource = new();

    public LoadoutImportProgressOverlayViewModel(string loadoutName)
    {
        Description = string.Format(Language.LoadoutImport_ProgressText, loadoutName);
        CommandCancel = new ReactiveCommand(_ => RequestCancel());
    }

    public string Description { get; }

    public CancellationToken CancellationToken => _cancellationTokenSource.Token;

    [Reactive] public bool IsCancelling { get; private set; }

    public ReactiveCommand CommandCancel { get; }

    /// <summary>
    /// Stops the import at its next checkpoint. The overlay itself is closed by the caller once the import
    /// task has ended, so the user sees the cancelling state instead of the dialog vanishing while work
    /// is still winding down.
    /// </summary>
    internal void RequestCancel()
    {
        if (IsCancelling) return;
        IsCancelling = true;
        _cancellationTokenSource.Cancel();
    }
}