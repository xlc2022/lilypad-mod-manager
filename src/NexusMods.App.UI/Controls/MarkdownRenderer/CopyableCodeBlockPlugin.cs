using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using ColorDocument.Avalonia;
using ColorDocument.Avalonia.DocumentElements;
using Markdown.Avalonia;
using Markdown.Avalonia.Parsers;
using Markdown.Avalonia.Plugins;
using NexusMods.App.UI.Resources;
using NexusMods.UI.Sdk.Icons;

namespace NexusMods.App.UI.Controls.MarkdownRenderer;

/// <summary>
/// Replaces the code blocks of Markdown.Avalonia, which show their text in a plain <see cref="TextBlock"/> that can't
/// be selected, with a block whose text can be selected and that has a copy button. Diagnostics and dialogs use code
/// blocks for text the user has to paste somewhere else, such as Steam launch options.
/// </summary>
public sealed class CopyableCodeBlockPlugin : IMdAvPlugin
{
    /// <summary>
    /// Class put on the border, scroll viewer and text of every code block, like Markdown.Avalonia's own.
    /// </summary>
    public const string CodeBlockClass = "CodeBlock";

    /// <summary>
    /// How long the copy button shows that the text was copied.
    /// </summary>
    private static readonly TimeSpan CopiedFeedbackDuration = TimeSpan.FromSeconds(2);

    // Markdown.Avalonia names its two code block parsers like this; overrides are matched by name.
    private const string FencedParserName = "CodeBlocksWithLangEvaluator";
    private const string IndentedParserName = "CodeBlocksWithoutLangEvaluator";

    private static readonly Regex NewlinesLeadingTrailing = new(@"^\n+|\n+\z", RegexOptions.Compiled);

    public void Setup(SetupInfo info)
    {
        info.Register(new FencedOverride(info));
        info.Register(new IndentedOverride());
    }

    /// <summary>
    /// Returns the code of a fenced block (<c>```</c>) whose opening line is <paramref name="firstMatch"/>, with the
    /// same rules as Markdown.Avalonia: the block ends at the next line that holds only the same fence. An unclosed
    /// block is not a code block unless <paramref name="allowUnclosed"/> is set, and then runs to the end of the text.
    /// </summary>
    public static bool TryGetFencedCode(string text, Match firstMatch, bool allowUnclosed, out string code, out int parseTextBegin, out int parseTextEnd)
    {
        var fence = firstMatch.Groups[1].Value;
        var codeBegin = firstMatch.Index + firstMatch.Length;
        var closing = new Regex("\n[ ]*" + fence + "[ ]*\n").Match(text, codeBegin);

        int codeEnd;
        if (closing.Success)
        {
            codeEnd = closing.Index;
            parseTextEnd = closing.Index + closing.Length;
        }
        else if (allowUnclosed)
        {
            codeEnd = text.Length;
            parseTextEnd = text.Length;
        }
        else
        {
            code = string.Empty;
            parseTextBegin = parseTextEnd = -1;
            return false;
        }

        parseTextBegin = firstMatch.Index;
        code = text.Substring(codeBegin, codeEnd - codeBegin);
        return true;
    }

    /// <summary>
    /// Returns the code of a block indented by four spaces, with the indentation removed, like Markdown.Avalonia.
    /// </summary>
    public static string GetIndentedCode(Match firstMatch)
    {
        var lines = firstMatch.Groups[1].Value
            .Split('\n')
            .Select(line => RemoveIndent(line, indentCount: 4));

        return NewlinesLeadingTrailing.Replace(string.Join("\n", lines), string.Empty);
    }

    // Same as Markdown.Avalonia's TextUtil.DetentLineBestEffort (internal there): a tab counts up to the next stop of 4.
    private static string RemoveIndent(string line, int indentCount)
    {
        var index = 0;
        var columns = 0;
        while (columns < indentCount && index < line.Length)
        {
            if (line[index] == ' ')
            {
                index++;
                columns++;
            }
            else if (line[index] == '\t')
            {
                index++;
                columns = ((columns >> 2) + 1) << 2;
            }
            else
            {
                break;
            }
        }

        return line[index..];
    }

    /// <summary>
    /// Builds the control for one code block: selectable text that scrolls sideways, and a copy button on the right.
    /// </summary>
    public static Border CreateCodeBlock(string code)
    {
        var text = new SelectableTextBlock
        {
            Text = code,
            TextWrapping = TextWrapping.NoWrap,
        };
        text.Classes.Add(CodeBlockClass);

        var scrollViewer = new ScrollViewer
        {
            Content = text,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        scrollViewer.Classes.Add(CodeBlockClass);

        var copyButton = new StandardButton
        {
            LeftIcon = IconValues.Copy,
            ShowIcon = StandardButton.ShowIconOptions.IconOnly,
            ShowLabel = false,
            Type = StandardButton.Types.Tertiary,
            Fill = StandardButton.Fills.None,
            Size = StandardButton.Sizes.Toolbar,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
        };
        copyButton.Classes.Add(CodeBlockClass);
        SetCopyState(copyButton, copied: false);
        copyButton.Click += async (_, _) => await CopyAsync(copyButton, code);

        Grid.SetColumn(scrollViewer, 0);
        Grid.SetColumn(copyButton, 1);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { scrollViewer, copyButton },
        };

        var border = new Border { Child = grid };
        border.Classes.Add(CodeBlockClass);
        return border;
    }

    private static async Task CopyAsync(StandardButton button, string code)
    {
        var clipboard = TopLevel.GetTopLevel(button)?.Clipboard
                        ?? throw new InvalidOperationException("The code block's copy button isn't in a window with a clipboard");

        await clipboard.SetTextAsync(code);

        SetCopyState(button, copied: true);
        DispatcherTimer.RunOnce(() => SetCopyState(button, copied: false), CopiedFeedbackDuration);
    }

    private static void SetCopyState(StandardButton button, bool copied)
    {
        var label = copied ? Language.MarkdownCodeBlock_CopiedTooltip : Language.MarkdownCodeBlock_CopyTooltip;
        button.LeftIcon = copied ? IconValues.Check : IconValues.Copy;
        ToolTip.SetTip(button, label);
        AutomationProperties.SetName(button, label);
    }

    private sealed class FencedOverride : BlockOverride2
    {
        private readonly SetupInfo _info;

        public FencedOverride(SetupInfo info) : base(FencedParserName)
        {
            _info = info;
        }

        public override IEnumerable<DocumentElement>? Convert2(string text, Match firstMatch, ParseStatus status, IMarkdownEngine2 engine, out int parseTextBegin, out int parseTextEnd)
        {
            if (!TryGetFencedCode(text, firstMatch, _info.EnablePreRenderingCodeBlock, out var code, out parseTextBegin, out parseTextEnd))
                return null;

            return [new UnBlockElement(CreateCodeBlock(code))];
        }
    }

    private sealed class IndentedOverride : BlockOverride2
    {
        public IndentedOverride() : base(IndentedParserName) { }

        public override IEnumerable<DocumentElement> Convert2(string text, Match firstMatch, ParseStatus status, IMarkdownEngine2 engine, out int parseTextBegin, out int parseTextEnd)
        {
            parseTextBegin = firstMatch.Index;
            parseTextEnd = firstMatch.Index + firstMatch.Length;
            return [new UnBlockElement(CreateCodeBlock(GetIndentedCode(firstMatch)))];
        }
    }
}
