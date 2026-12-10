using NexusMods.App.UI.Dialog;
using NexusMods.App.UI.Dialog.Enums;
using NexusMods.App.UI.Resources;
using NexusMods.UI.Sdk.Dialog;
using NexusMods.UI.Sdk.Dialog.Enums;

namespace NexusMods.App.UI.Pages.MyLoadouts;

/// <summary>
/// Asks the user for a loadout name, for renaming a loadout and for naming an imported setup.
/// </summary>
public static class LoadoutNamePrompt
{
    /// <summary>
    /// Shows the dialog until the user accepts a name that isn't blank, or cancels.
    /// Returns the trimmed name, or null when the user cancelled.
    /// </summary>
    /// <param name="showDialog">Shows a dialog and returns what the user chose.</param>
    /// <param name="createDialog">Creates the dialog from the text to prefill and the error to show (or null).</param>
    /// <param name="initialName">The name to prefill.</param>
    public static async Task<string?> Ask(
        Func<IDialog, Task<StandardDialogResult>> showDialog,
        Func<string, string?, IDialog> createDialog,
        string initialName)
    {
        var text = initialName;
        string? error = null;
        while (true)
        {
            var result = await showDialog(createDialog(text, error));
            if (result.ButtonId != ButtonDefinitionId.Accept) return null;

            var name = result.InputText?.Trim();
            if (!string.IsNullOrEmpty(name)) return name;

            text = result.InputText ?? string.Empty;
            error = Language.LoadoutName_BlankError;
        }
    }

    /// <summary>
    /// The dialog that renames an existing loadout.
    /// </summary>
    public static IDialog RenameDialog(string currentName, string inputText, string? error)
    {
        return CreateDialog(
            Language.LoadoutRename_Title,
            string.Format(Language.LoadoutRename_Text, currentName),
            Language.LoadoutRename_Button,
            inputText,
            error
        );
    }

    /// <summary>
    /// The dialog that names the loadout a setup file is imported as.
    /// </summary>
    public static IDialog ImportDialog(string inputText, string? error)
    {
        return CreateDialog(
            Language.LoadoutImport_NameTitle,
            Language.LoadoutImport_NameText,
            Language.LoadoutImport_NameButton,
            inputText,
            error
        );
    }

    private static IDialog CreateDialog(string title, string text, string acceptText, string inputText, string? error)
    {
        return DialogFactory.CreateStandardDialog(
            title,
            new StandardDialogParameters
            {
                Text = text,
                InputLabel = Language.LoadoutName_InputLabel,
                InputWatermark = Language.LoadoutName_InputWatermark,
                InputText = inputText,
                BottomText = error ?? string.Empty,
            },
            [
                DialogStandardButtons.Cancel,
                new DialogButtonDefinition(
                    acceptText,
                    ButtonDefinitionId.Accept,
                    ButtonAction.Accept,
                    ButtonStyling.Primary
                ),
            ],
            DialogWindowSize.Small
        );
    }
}
