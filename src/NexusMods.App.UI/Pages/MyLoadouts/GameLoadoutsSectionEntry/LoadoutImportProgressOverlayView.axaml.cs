using Avalonia.ReactiveUI;
using R3;
using ReactiveUI;

namespace NexusMods.App.UI.Pages.MyLoadouts.GameLoadoutsSectionEntry;

public partial class LoadoutImportProgressOverlayView : ReactiveUserControl<ILoadoutImportProgressOverlayViewModel>
{
    public LoadoutImportProgressOverlayView()
    {
        InitializeComponent();

        this.WhenActivated(disposables =>
        {
            this.BindCommand(ViewModel, vm => vm.CommandCancel, view => view.ButtonCancel)
                .AddTo(disposables);

            this.OneWayBind(ViewModel, vm => vm.Description, view => view.DescriptionTextBlock.Text)
                .AddTo(disposables);

            this.WhenAnyValue(view => view.ViewModel!.IsCancelling)
                .SubscribeWithErrorLogging(isCancelling =>
                {
                    // While cancelling, the spinner becomes a note and the button can't be pressed again;
                    // the overlay closes once the import task has ended.
                    CancellingTextBlock.IsVisible = isCancelling;
                    Spinner.IsVisible = !isCancelling;
                    ButtonCancel.IsEnabled = !isCancelling;
                }).AddTo(disposables);
        });
    }
}