using System.Reactive.Disposables;
using Avalonia.ReactiveUI;
using JetBrains.Annotations;
using ReactiveUI;

namespace NexusMods.App.UI.Controls.MarkdownRenderer;

[UsedImplicitly]
public partial class MarkdownRendererView : ReactiveUserControl<IMarkdownRendererViewModel>
{
    public MarkdownRendererView()
    {
        InitializeComponent();

        // code blocks get selectable text and a copy button
        MarkdownScrollViewer.Plugins.Plugins.Add(new CopyableCodeBlockPlugin());

        this.WhenActivated(disposables =>
        {
            var viewModel = ViewModel!;

            MarkdownScrollViewer.Plugins.HyperlinkCommand = viewModel.OpenLinkCommand;
            MarkdownScrollViewer.Plugins.PathResolver = viewModel.PathResolver;
            MarkdownScrollViewer.Plugins.Plugins.Add(viewModel.ImageResolverPlugin);

            this.OneWayBind(ViewModel, vm => vm.Contents, view => view.MarkdownScrollViewer.Markdown)
                .DisposeWith(disposables);
        });
    }
}
