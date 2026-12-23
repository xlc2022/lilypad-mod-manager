using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.ReactiveUI;
using JetBrains.Annotations;
using ReactiveUI;

namespace NexusMods.App.UI.Pages.Changelog;

[UsedImplicitly]
public partial class ChangelogPageView : ReactiveUserControl<IChangelogPageViewModel>
{
    public ChangelogPageView()
    {
        InitializeComponent();

        const string firstItem = "All Versions";
        ComboBox.ItemsSource = new[] { firstItem };

        this.WhenActivated(disposables =>
        {
            this.OneWayBind(ViewModel, vm => vm.MarkdownRendererViewModel, view => view.ViewModelViewHost.ViewModel)
                .DisposeWith(disposables);

            this.WhenAnyValue(vm => vm.ViewModel!.ParsedChangelog)
                .WhereNotNull()
                .Select(parsedChangelog => parsedChangelog.Versions
                    .Select(kv => kv.Key.ToString())
                    .Prepend(firstItem)
                    .ToArray()
                )
                .SubscribeWithErrorLogging(items =>
                {
                    ComboBox.ItemsSource = items;
                    // the index can only be selected once its item is there
                    ComboBox.SelectedIndex = ViewModel!.SelectedIndex;
                })
                .DisposeWith(disposables);

            this.OneWayBind(ViewModel, vm => vm.SelectedIndex, view => view.ComboBox.SelectedIndex)
                .DisposeWith(disposables);

            // the ComboBox has no selection (-1) while its items change
            this.WhenAnyValue(view => view.ComboBox.SelectedIndex)
                .Where(index => index >= 0)
                .BindTo(this, view => view.ViewModel!.SelectedIndex)
                .DisposeWith(disposables);
        });
    }
}
