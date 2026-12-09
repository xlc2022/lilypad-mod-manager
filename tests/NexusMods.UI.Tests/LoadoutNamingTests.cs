using FluentAssertions;
using NexusMods.App.UI.Dialog;
using NexusMods.App.UI.Pages.MyLoadouts;
using NexusMods.App.UI.Pages.MyLoadouts.GameLoadoutsSectionEntry;
using NexusMods.App.UI.Resources;
using NexusMods.Collections.Portability;
using NexusMods.Sdk;
using NexusMods.UI.Sdk.Dialog;
using NexusMods.UI.Sdk.Dialog.Enums;

namespace NexusMods.UI.Tests;

public class LoadoutNamingTests
{
    private static StandardDialogResult Accept(string text) => new() { ButtonId = ButtonDefinitionId.Accept, InputText = text };
    private static StandardDialogResult Cancel(string text) => new() { ButtonId = ButtonDefinitionId.Cancel, InputText = text };

    /// <summary>Answers the prompt's dialogs in order and records what each was opened with.</summary>
    private static async Task<(string? Name, List<(string Text, string? Error)> Shown)> Answer(string initialName, params StandardDialogResult[] answers)
    {
        var shown = new List<(string Text, string? Error)>();
        var next = 0;
        var name = await LoadoutNamePrompt.Ask(
            _ => Task.FromResult(answers[next++]),
            (text, error) =>
            {
                shown.Add((text, error));
                return LoadoutNamePrompt.ImportDialog(text, error);
            },
            initialName
        );
        return (name, shown);
    }

    [Fact]
    public async Task PromptIsPrefilledAndReturnsTheTrimmedName()
    {
        var (name, shown) = await Answer("Old name", Accept("  New name  "));

        name.Should().Be("New name");
        shown.Should().Equal([("Old name", null)]);
    }

    [Fact]
    public async Task CancelReturnsNoNameEvenAfterEditing()
    {
        var (name, _) = await Answer("Old name", Cancel("Edited"));

        name.Should().BeNull();
    }

    [Fact]
    public async Task BlankNameIsRejectedAndAskedAgain()
    {
        var (name, shown) = await Answer("Old name", Accept("   "), Accept(""), Accept("Kept"));

        name.Should().Be("Kept");
        shown.Should().Equal([
            ("Old name", null),
            ("   ", Language.LoadoutName_BlankError),
            ("", Language.LoadoutName_BlankError),
        ]);
    }

    [Fact]
    public async Task CancelAfterABlankNameReturnsNoName()
    {
        var (name, _) = await Answer("Old name", Accept(" "), Cancel(" "));

        name.Should().BeNull();
    }

    private static readonly LoadoutPackageManifest Manifest = new()
    {
        FormatVersion = LoadoutPackage.CurrentFormatVersion,
        CreatedBy = "test",
        CreatedAt = DateTimeOffset.UnixEpoch,
        LoadoutName = "Exported name",
        GameId = 3333,
        GameName = "Cyberpunk 2077",
        Store = "Steam",
    };

    [Fact]
    public async Task ImportCancelledAtTheNameStopsBeforeAnythingElse()
    {
        var versionAsked = false;
        var options = await GameLoadoutsSectionEntryViewModel.AskImportOptions(
            Manifest,
            _ => Task.FromResult<string?>(null),
            () =>
            {
                versionAsked = true;
                return Task.FromResult<VanityVersion?>(null);
            }
        );

        options.Should().BeNull("the import doesn't start, so nothing is downloaded or created");
        versionAsked.Should().BeFalse();
    }

    [Fact]
    public async Task ImportUsesTheNameFromThePromptPrefilledFromTheFile()
    {
        string? prefilled = null;
        var options = await GameLoadoutsSectionEntryViewModel.AskImportOptions(
            Manifest,
            initial =>
            {
                prefilled = initial;
                return Task.FromResult<string?>("Chosen name");
            },
            () => Task.FromResult<VanityVersion?>(VanityVersion.From("2.31"))
        );

        prefilled.Should().Be("Exported name");
        options.Should().Be(new LoadoutImportOptions { Name = "Chosen name", GameVersion = VanityVersion.From("2.31") });
    }
}
