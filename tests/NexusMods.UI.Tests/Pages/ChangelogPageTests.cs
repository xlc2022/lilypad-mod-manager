using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.App.UI.Controls.MarkdownRenderer;
using NexusMods.App.UI.Pages.Changelog;
using NexusMods.App.UI.Windows;
using NexusMods.UI.Tests.Framework;
using NSubstitute;
using Window = Avalonia.Controls.Window;

namespace NexusMods.UI.Tests.Pages;

public class ChangelogPageTests(IServiceProvider provider) : AUiTest(provider)
{
    private const string Changelog = "# v0.3.0 2026-03-03\nthree\n\n# v0.2.0 2026-02-02\ntwo\n\n# v0.1.0 2026-01-01\none\n";

    [Fact]
    public async Task AssemblyVersionSelectsItsSectionAndAllVersionsCanBeChosen()
    {
        // this constructor makes a renderer that downloads nothing
        var renderer = new MarkdownRendererViewModel();
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IMarkdownRendererViewModel)).Returns(renderer);

        ChangelogPageViewModel viewModel = null!;
        ChangelogPageView view = null!;
        Window window = null!;
        await OnUi(() =>
        {
            viewModel = new ChangelogPageViewModel(services, Provider.GetRequiredService<IWindowManager>())
            {
                // release builds have a fourth number
                TargetVersion = new Version(0, 2, 0, 0),
            };
            view = new ChangelogPageView { ViewModel = viewModel };
            window = new Window { Content = view };
            window.Show();
        });
        await EventuallyOnUi(() => renderer.MarkdownUri.Should().NotBeNull());

        await OnUi(() => renderer.Contents = Changelog);
        await WindowHost.Flush();

        await OnUi(() =>
        {
            renderer.Contents.Should().Contain("two").And.NotContain("one").And.NotContain("three");
            view.ComboBox.SelectedItem.Should().Be("0.2.0");

            view.ComboBox.SelectedIndex = 0;
            renderer.Contents.Should().Be(Changelog);

            window.Hide();
        });
    }
}
