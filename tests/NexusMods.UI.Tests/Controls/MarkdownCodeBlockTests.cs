using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Markdown.Avalonia;
using NexusMods.App.UI.Controls;
using NexusMods.App.UI.Controls.MarkdownRenderer;
using NexusMods.UI.Sdk.Icons;

namespace NexusMods.UI.Tests.Controls;

public class MarkdownCodeBlockTests(IServiceProvider provider) : AUiTest(provider)
{
    private const string LaunchOptions = "WINEDLLOVERRIDES=\"winmm=n,b;version=n,b\" %command%";

    // same shape as the text WineDiagnosticHelper writes for Steam: the closing fence has trailing spaces
    private const string Markdown = $"""
        * Open Steam
        * Update "Launch Options" to be the following:

        ```
        {LaunchOptions}
        ```

        Or set it yourself:

            export WINEDLLOVERRIDES
            run game

        Then start the game.

        """;

    [Fact]
    public async Task CodeBlocks_AreSelectableAndCanBeCopied()
    {
        await using var host = await App.GetControl<MarkdownRendererView, MarkdownRendererViewModel, IMarkdownRendererViewModel>();

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            host.ViewModel.Contents = Markdown;
            host.Window.UpdateLayout();
        });

        var button = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            host.View.FindControl<MarkdownScrollViewer>("MarkdownScrollViewer")!.SelectionEnabled.Should().BeTrue();

            var codeTexts = host.View.GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Where(text => text.Classes.Contains(CopyableCodeBlockPlugin.CodeBlockClass))
                .Select(text => text.Text)
                .ToArray();
            codeTexts.Should().Equal(LaunchOptions, "export WINEDLLOVERRIDES\nrun game");

            // nothing is left in Markdown.Avalonia's own code block, whose text can't be selected
            host.View.GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(text => text is not SelectableTextBlock)
                .Should().NotContain(text => text.Text == LaunchOptions);

            var buttons = host.View.GetVisualDescendants()
                .OfType<StandardButton>()
                .Where(b => b.Classes.Contains(CopyableCodeBlockPlugin.CodeBlockClass))
                .ToArray();
            buttons.Should().HaveCount(2);

            var first = buttons[0];
            first.LeftIcon.Should().Be(IconValues.Copy);
            ToolTip.GetTip(first).Should().Be("Copy to clipboard");
            AutomationProperties.GetName(first).Should().Be("Copy to clipboard");

            first.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return first;
        });

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var clipboard = TopLevel.GetTopLevel(button)!.Clipboard!;
            (await clipboard.GetTextAsync()).Should().Be(LaunchOptions);

            button.LeftIcon.Should().Be(IconValues.Check);
            ToolTip.GetTip(button).Should().Be("Copied");
            AutomationProperties.GetName(button).Should().Be("Copied");
        });
    }

    [Fact]
    public async Task UnclosedFence_IsNotACodeBlock()
    {
        await using var host = await App.GetControl<MarkdownRendererView, MarkdownRendererViewModel, IMarkdownRendererViewModel>();

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            host.ViewModel.Contents = "Text\n\n```\nnot closed\n";
            host.Window.UpdateLayout();

            host.View.GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Should().NotContain(text => text.Classes.Contains(CopyableCodeBlockPlugin.CodeBlockClass));
        });
    }
}
