using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.GuidedInstallers;
using NexusMods.Abstractions.GuidedInstallers.ValueObjects;
using NexusMods.Paths;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Library;
using GroupId = NexusMods.Abstractions.GuidedInstallers.ValueObjects.GroupId;
using Option = NexusMods.Abstractions.GuidedInstallers.Option;
using OptionGroup = NexusMods.Abstractions.GuidedInstallers.OptionGroup;
using OptionGroupType = NexusMods.Abstractions.GuidedInstallers.OptionGroupType;
using OptionType = NexusMods.Abstractions.GuidedInstallers.OptionType;

namespace NexusMods.Games.FOMOD.CoreDelegates;

/// <summary>
/// Connects the script of one mod with an <see cref="IGuidedInstaller"/>.
/// </summary>
/// <remarks>
/// The FOMOD library was made for a UI in another process: it answers each of our calls (<see cref="_selectOptions"/>,
/// <see cref="_continueToNextStep"/>) from a background task, by calling <see cref="UpdateState"/> or
/// <see cref="EndDialog"/> exactly once. These only queue what they get. <see cref="RunAsync"/> takes one answer at a time,
/// so nothing is handled twice or gets lost, no matter how late the library calls.
/// </remarks>
public sealed class UiDelegates : FomodInstaller.Interface.ui.IUIDelegates
{
    /// <summary>
    /// Created by the executor, this delegate notifies the executor about which options the
    /// user selected.
    /// </summary>
    /// <param name="stepId">
    /// The ID of the step where the user selected the options.
    /// This is most likely going to be the current step.
    /// </param>
    /// <param name="selectedGroupId">The ID of the selected group.</param>
    /// <param name="selectedOptionIds">The IDs of the selected options.</param>
    private delegate void SelectOptions(int stepId, int selectedGroupId, int[] selectedOptionIds);

    private static void DummySelectOptions(int stepId, int selectedGroupId, int[] selectedOptionIds) { }

    /// <summary>
    /// Created by the executor, this delegate notifies the executor that the installer should
    /// proceed to the next or previous step.
    /// </summary>
    /// <param name="forward">Whether to move forward or backwards in the installer.</param>
    /// <param name="currentStepId">The ID of the current step.</param>
    private delegate void ContinueToNextStep(bool forward, int currentStepId);

    private static void DummyContinueToNextStep(bool forward, int currentStepId) { }

    private readonly ILogger<UiDelegates> _logger;
    private readonly IGuidedInstaller _guidedInstaller;
    private readonly IReadOnlyDictionary<RelativePath, LibraryArchiveFileEntry.ReadOnly> _archiveFiles;

    private string _moduleName = string.Empty;
    private SelectOptions _selectOptions = DummySelectOptions;
    private ContinueToNextStep _continueToNextStep = DummyContinueToNextStep;

    private readonly Channel<(FomodInstaller.Interface.ui.InstallerStep[] Steps, int CurrentStepId)> _states =
        Channel.CreateUnbounded<(FomodInstaller.Interface.ui.InstallerStep[], int)>();

    /// <summary>
    /// What the user last selected in each group. The library forgets it for groups where nothing was selected.
    /// </summary>
    private readonly Dictionary<(int StepId, int GroupId), int[]> _selections = new();

    public UiDelegates(
        ILogger<UiDelegates> logger,
        IGuidedInstaller guidedInstaller,
        IReadOnlyDictionary<RelativePath, LibraryArchiveFileEntry.ReadOnly> archiveFiles)
    {
        _logger = logger;
        _guidedInstaller = guidedInstaller;
        _archiveFiles = archiveFiles;
    }

    public void StartDialog(
        string? moduleName,
        FomodInstaller.Interface.HeaderImage image,
        Action<int, int, int[]> select,
        Action<bool, int> cont,
        Action cancel)
    {
        _moduleName = moduleName ?? "FOMOD Installer";
        _selectOptions = new SelectOptions(select);
        _continueToNextStep = new ContinueToNextStep(cont);
    }

    public void EndDialog() => _states.Writer.TryComplete();

    public void ReportError(
        string title,
        string message,
        string details)
    {
        _logger.LogError("Reporting an error: {Title}: {Message}\n{Details}", title, message, details);
    }

    public void UpdateState(FomodInstaller.Interface.ui.InstallerStep[] installSteps, int currentStepId) =>
        _states.Writer.TryWrite((installSteps, currentStepId));

    /// <summary>
    /// Asks for the choices of every step until the script ends the dialog.
    /// </summary>
    /// <exception cref="OperationCanceledException">The user or the token cancelled the installation.</exception>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var isSetUp = false;
        try
        {
            while (await _states.Reader.WaitToReadAsync(cancellationToken))
            {
                var (installSteps, currentStepId) = await _states.Reader.ReadAsync(cancellationToken);

                if (!isSetUp)
                {
                    isSetUp = true;
                    await _guidedInstaller.SetupInstaller(_moduleName, cancellationToken);
                }

                await HandleStep(installSteps, currentStepId, cancellationToken);
            }
        }
        finally
        {
            if (isSetUp) _guidedInstaller.CleanupInstaller();
        }
    }

    private async Task HandleStep(FomodInstaller.Interface.ui.InstallerStep[] installSteps, int currentStepId, CancellationToken cancellationToken)
    {
        var step = ToGuidedInstallationStep(installSteps, currentStepId);

        // Progress is computed as currentIndex + 1 /(all steps before the current step + future visible steps + 1).
        // The +1 are to avoid having the bar at 0% when we're at the first step, and to account for the extra finish screen.
        var progress = Percent.Create(
            current: currentStepId + 1,
            maximum: currentStepId + 1 + installSteps.Skip(currentStepId + 1).Count(step => step.visible) + 1
        );

        var result = await _guidedInstaller.RequestUserChoice(step, progress, cancellationToken);

        if (result.IsCancelInstallation) throw new OperationCanceledException("The user cancelled the installation");
        if (result.IsGoToPreviousStep)
        {
            _continueToNextStep(forward: false, currentStepId);
            return;
        }

        var selectedOptions = result.AsT2.SelectedOptions
            .Select(static selected => (selected.GroupId, selected.OptionId))
            .ToHashSet();

        // The library has its own default selection, so it must be told about every group, even if nothing is selected in it.
        // The IDs of the library are the positions of the groups and options.
        for (var groupId = 0; groupId < step.Groups.Length; groupId++)
        {
            var group = step.Groups[groupId];
            var selectedOptionIds = Enumerable.Range(0, group.Options.Length)
                .Where(i => group.Options[i].Type == OptionType.Required || selectedOptions.Contains((group.Id, group.Options[i].Id)))
                .ToArray();

            _selections[(currentStepId, groupId)] = selectedOptionIds;
            _selectOptions(currentStepId, groupId, selectedOptionIds);

            // The library changes its state in the background, and the next call must not come before it is done
            await _states.Reader.ReadAsync(cancellationToken);
        }

        _continueToNextStep(forward: true, currentStepId);
    }

    private GuidedInstallationStep ToGuidedInstallationStep(
        IList<FomodInstaller.Interface.ui.InstallerStep> installSteps,
        int currentStepId)
    {
        var groups = installSteps[currentStepId].optionalFileGroups;

        var stepGroups = groups.group.Select(group =>
        {
            var groupId = GroupId.From(Guid.NewGuid());
            var groupType = ConvertOptionGroupType(group.type);
            var earlierSelection = _selections.GetValueOrDefault((currentStepId, group.id));

            return new OptionGroup
            {
                Id = groupId,
                Type = groupType,
                Name = group.name,
                Options = ToOptions(group, groupType, earlierSelection).ToArray(),
            };
        });

        return new GuidedInstallationStep
        {
            Id = StepId.From(Guid.NewGuid()),
            Name = installSteps[currentStepId].name ?? string.Empty,
            Index = currentStepId,
            Groups = stepGroups.ToArray(),
            HasPreviousStep = currentStepId != 0,
            HasNextStep = currentStepId != installSteps.Count - 1,
        };
    }

    private IEnumerable<Option> ToOptions(
        FomodInstaller.Interface.ui.Group group,
        OptionGroupType optionGroupType,
        int[]? earlierSelection)
    {
        return group.options.Select(option =>
        {
            var optionType = MakeOptionType(option);

            // NOTE(erri120): If the group only contains a single option that is required by the group type,
            // the option type should be set to required. Some authors and FOMOD builders aren't doing this
            // automatically, so we have to change the type to required afterwards.
            if (group.options.Length == 1 && optionGroupType is OptionGroupType.ExactlyOne or OptionGroupType.AtLeastOne)
            {
                optionType = OptionType.Required;
            }

            // All options of such a group are installed together
            if (group.type == "SelectAll" && optionType is not OptionType.Disabled)
            {
                optionType = OptionType.Required;
            }

            return new Option
            {
                Id = OptionId.From(Guid.NewGuid()),
                Name = option.name,
                Description = string.IsNullOrWhiteSpace(option.description) ? null : option.description,
                Image = CreateOptionImage(option),
                Type = optionType,
                IsSelected = earlierSelection?.Contains(option.id) ?? option.selected,
            };
        });
    }

    private OptionImage? CreateOptionImage(FomodInstaller.Interface.ui.Option option)
    {
        var image = option.image;
        if (image is null) return null;
        if (Uri.TryCreate(image, UriKind.Absolute, out var uri)) return new OptionImage(uri);

        var path = RelativePath.FromUnsanitizedInput(image);

        if (!_archiveFiles.TryGetValue(path, out var libraryArchiveEntry))
        {
            _logger.LogWarning("Image at `{Path}` doesn't exist in the archive", path);
            return null;
        }

        return new OptionImage(new OptionImage.ImageStoredFile(libraryArchiveEntry.AsLibraryFile().Hash));
    }

    private static OptionType MakeOptionType(FomodInstaller.Interface.ui.Option option)
    {
        var state = option.type switch
        {
            "Required" => OptionType.Required,
            "NotUsable" => OptionType.Disabled,
            "Recommended" => OptionType.PreSelected,
            _ => OptionType.Available,
        };

        return state;
    }

    private static OptionGroupType ConvertOptionGroupType(string input)
    {
        return input switch
        {
            "SelectAtLeastOne" => OptionGroupType.AtLeastOne,
            "SelectAtMostOne" => OptionGroupType.AtMostOne,
            "SelectExactlyOne" => OptionGroupType.ExactlyOne,
            _ => OptionGroupType.Any,
        };
    }
}
