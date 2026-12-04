using System.Reactive;
using NexusMods.UI.Sdk;
using ReactiveUI;

namespace NexusMods.App.UI.Controls.LoadoutCard;

public interface ICreateNewLoadoutCardViewModel : IViewModelInterface
{
    ReactiveCommand<Unit, Unit> AddLoadoutCommand { get; }

    /// <summary>
    /// Imports a setup file exported from another installation as a new loadout.
    /// </summary>
    ReactiveCommand<Unit, Unit> ImportLoadoutCommand { get; }
}
