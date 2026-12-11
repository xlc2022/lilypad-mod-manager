using Avalonia.Controls;
using Avalonia.ReactiveUI;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.App.UI.Overlays;
using NexusMods.App.UI.Pages.MyLoadouts.GameLoadoutsSectionEntry;

namespace NexusMods.UI.Tests.Overlays;

public class LoadoutImportProgressOverlayViewTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task QueuedImportProgressAppearsInTheOverlayHost()
    {
        await OnUi(() =>
        {
            var controller = Provider.GetRequiredService<IOverlayController>();
            var progress = new LoadoutImportProgressOverlayViewModel("Night City playthrough");
            controller.Enqueue(progress);

            var host = new ViewModelViewHost { ViewModel = controller.CurrentOverlay };
            var window = new Window { Content = host };
            try
            {
                window.Show();
                // ReactiveUI resolves and binds views when Avalonia raises Loaded.
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);

                var view = host.Content.Should().BeOfType<LoadoutImportProgressOverlayView>().Subject;
                view.IsEffectivelyVisible.Should().BeTrue();
                view.GetVisualDescendants().OfType<TextBlock>()
                    .Should().Contain(text => text.Text == progress.Description);
            }
            finally
            {
                progress.Close();
                window.Close();
            }
        });
    }
}
