using System.Reactive;
using Avalonia.Media;
using NexusMods.App.UI.Controls.LoadoutBadge;
using NexusMods.UI.Sdk;
using ReactiveUI;

namespace NexusMods.App.UI.Controls.LoadoutCard;

public interface ILoadoutCardViewModel : IViewModelInterface
{
    ILoadoutBadgeViewModel LoadoutBadgeViewModel { get; }
    
    string LoadoutName { get; }
    
    IImage? LoadoutImage { get; }
    
    bool IsLoadoutApplied { get; }
    
    string HumanizedLoadoutLastApplyTime { get; }
    
    string HumanizedLoadoutCreationTime { get; }
    
    string LoadoutModCount { get; }
    
    bool IsDeleting { get; }
    
    bool IsSkeleton { get; }
    
    bool IsLastLoadout { get; }
    
    ReactiveCommand<Unit, Unit> VisitLoadoutCommand { get; }
    
    ReactiveCommand<Unit, Unit> CloneLoadoutCommand { get; }
    
    ReactiveCommand<Unit, Unit> DeleteLoadoutCommand { get; }

    /// <summary>
    /// Asks for a new name and renames the loadout in place.
    /// </summary>
    ReactiveCommand<Unit, Unit> RenameLoadoutCommand { get; }

    /// <summary>
    /// Exports the loadout to a single setup file that another installation can import.
    /// </summary>
    ReactiveCommand<Unit, Unit> ExportLoadoutCommand { get; }

    /// <summary>
    /// Checks that the game folder has the same files as the machine a setup file was exported from.
    /// </summary>
    ReactiveCommand<Unit, Unit> CompareSetupCommand { get; }
}
