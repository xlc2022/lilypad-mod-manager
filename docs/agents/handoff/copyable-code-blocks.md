# Copyable code blocks and text in diagnostics and dialogs

- **Branch:** `claude/project-thread-vz4zdq`
- **PR:** #75 (ready)
- **Status item:** new Done line "Selectable, copyable diagnostic text"
- **Last updated:** 2026-12-08

## Goal

Text the user has to paste elsewhere (the Steam launch options in the Wine DLL override diagnostic) can be selected
and copied, with a copy button on each code block.

## Decisions

- Markdown.Avalonia draws code blocks as a plain `TextBlock` that can't be selected and that its own document
  selection skips. `CopyableCodeBlockPlugin` overrides its two code block parsers by name
  (`CodeBlocksWithLangEvaluator`, `CodeBlocksWithoutLangEvaluator`) and builds a `SelectableTextBlock` plus an
  icon-only copy button (tooltip "Copy to clipboard", "Copied" with a check icon for 2 seconds).
- `SelectionEnabled="True"` on the `MarkdownScrollViewer` makes the rest of the Markdown selectable (Ctrl+C copies).
- Every Markdown view in the app goes through `MarkdownRendererView` (diagnostic details, dialogs, message boxes,
  setting descriptions), so all of them get this.

## State

- Done and verified: `MarkdownCodeBlockTests` (UI tests, headless) check the code text, the button, the clipboard
  and the copied state, and fail without the plugin. Headless screenshot checked.
- Not verified: on a real Windows/Linux desktop (mouse selection, clipboard).
- Moving code to Rust? not applicable (UI).

## Next steps

1. Owner checks the Cyberpunk Wine diagnostic on a real machine.

## Files and areas touched

`src/NexusMods.App.UI/Controls/MarkdownRenderer/*`, `Resources/Language.resx` + `Language.Designer.cs` (hot file,
two new strings), `tests/NexusMods.UI.Tests/Controls/MarkdownCodeBlockTests.cs`, docs.

## Traps and open questions

- If Markdown.Avalonia renames its code block parsers, the override stops applying; `MarkdownCodeBlockTests` fails.
