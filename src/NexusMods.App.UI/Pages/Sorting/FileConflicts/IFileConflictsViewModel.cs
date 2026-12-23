using System.ComponentModel;
using NexusMods.App.UI.Controls.Alerts;
using NexusMods.UI.Sdk;
using R3;

namespace NexusMods.App.UI.Pages.Sorting;

public interface IFileConflictsViewModel : IViewModelInterface
{
    R3.ReactiveCommand SwitchSortDirectionCommand { get; }
    
    FileConflictsTreeDataGridAdapter TreeDataGridAdapter { get; }

    IReadOnlyBindableReactiveProperty<ListSortDirection> SortDirectionCurrent { get; }

    IReadOnlyBindableReactiveProperty<bool> IsAscending { get; }

    /// <summary>
    /// Whether the user dismissed the help.
    /// </summary>
    AlertSettingsWrapper AlertSettingsWrapper { get; }

    /// <summary>
    /// Shows or hides the help.
    /// </summary>
    R3.ReactiveCommand ToggleAlertCommand { get; }
}
