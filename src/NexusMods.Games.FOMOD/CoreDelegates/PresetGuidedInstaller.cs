using FomodInstaller.Interface;
using FomodInstaller.Scripting.XmlScript;
using NexusMods.Abstractions.GuidedInstallers;
using NexusMods.Sdk.Jobs;
using OptionGroupType = NexusMods.Abstractions.GuidedInstallers.OptionGroupType;
using ScriptOptionGroup = FomodInstaller.Scripting.XmlScript.OptionGroup;
using ScriptOptionType = FomodInstaller.Scripting.XmlScript.OptionType;

namespace NexusMods.Games.FOMOD.CoreDelegates;

/// <summary>
/// A IGuidedInstaller implementation that uses a preset list of steps to make the same choices
/// a user previously made for specific steps.
/// </summary>
public class PresetGuidedInstaller : IGuidedInstaller
{
    /// <summary>
    /// The positions of the chosen options, by step and group.
    /// </summary>
    private readonly int[][][] _choices;

    /// <summary>
    /// Constructor. Finds the saved choices in the script and prepares the script for them.
    /// </summary>
    /// <exception cref="InvalidOperationException">The choices were saved for a different installer.</exception>
    public PresetGuidedInstaller(FomodOption[] steps, XmlScript script)
    {
        // Every step is saved, including the ones that weren't shown, so the position identifies the step.
        if (steps.Length != script.InstallSteps.Count)
            throw Mismatch($"they are for {steps.Length} pages, but it has {script.InstallSteps.Count}");

        _choices = script.InstallSteps.Select((step, index) => FindChoices(steps[index], step, index)).ToArray();

        foreach (var (step, groups) in script.InstallSteps.Zip(_choices))
        {
            // The user of the preset saw this step and could use these options. Whether that is also true here can depend
            // on other mods of the same collection, which may not be installed yet.
            if (groups.Any(static group => group.Length > 0)) step.VisibilityCondition = null;

            foreach (var (group, choices) in step.OptionGroups.Zip(groups))
            {
                foreach (var choice in choices)
                {
                    var option = group.Options[choice];
                    option.OptionTypeResolver = new ChosenOptionTypeResolver(option.OptionTypeResolver);
                }
            }
        }
    }

    private static int[][] FindChoices(FomodOption savedStep, InstallStep step, int index)
    {
        if ((savedStep.name ?? string.Empty) != (step.Name ?? string.Empty))
            throw Mismatch($"page {index + 1} is \"{savedStep.name}\" in the choices and \"{step.Name}\" in the installer");

        // Groups can share a name, or have none: the first saved one belongs to the first one in the installer, and so on.
        var savedGroups = savedStep.groups
            .GroupBy(static group => group.name ?? string.Empty)
            .ToDictionary(static group => group.Key, static group => new Queue<FomodGroup>(group));

        var choices = step.OptionGroups
            .Select(group => savedGroups.TryGetValue(group.Name ?? string.Empty, out var queue) && queue.TryDequeue(out var savedGroup)
                ? savedGroup.choices.Select(choice => FindOption(choice, group, step)).ToArray()
                : [])
            .ToArray();

        var unknownGroup = savedGroups.Values.SelectMany(static queue => queue).FirstOrDefault(static group => group.choices.Length > 0);
        if (unknownGroup is not null)
            throw Mismatch($"page \"{step.Name}\" has no group \"{unknownGroup.name}\"");

        return choices;
    }

    private static int FindOption(FomodChoice choice, ScriptOptionGroup group, InstallStep step)
    {
        var positions = Enumerable.Range(0, group.Options.Count).Where(i => group.Options[i].Name == choice.name).ToArray();
        if (positions.Length == 1) return positions[0];
        if (positions.Contains(choice.idx)) return choice.idx;
        throw Mismatch($"group \"{group.Name}\" on page \"{step.Name}\" has no option \"{choice.name}\"");
    }

    private static InvalidOperationException Mismatch(string reason) =>
        new($"The saved choices don't fit the mod's installer: {reason}");

    /// <inheritdoc/>
    public void Dispose() { }

    /// <inheritdoc/>
    public Task SetupInstaller(string name, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public void CleanupInstaller() { }

    /// <inheritdoc/>
    public Task<UserChoice> RequestUserChoice(GuidedInstallationStep installationStep, Percent progress, CancellationToken cancellationToken)
    {
        var choices = installationStep.Groups
            .Zip(_choices[installationStep.Index])
            .SelectMany(static tuple =>
            {
                var (group, positions) = tuple;

                // Nobody can leave such a group empty, so the user of the preset didn't see it. It keeps the installer's default.
                var options = group.Type == OptionGroupType.ExactlyOne && positions.Length == 0
                    ? group.Options.Where(static option => option.IsSelected)
                    : positions.Select(position => group.Options[position]);
                return options.Select(option => new SelectedOption(group.Id, option.Id));
            })
            .ToArray();

        return Task.FromResult(new UserChoice(new UserChoice.GoToNextStep(choices)));
    }

    /// <summary>
    /// Keeps an option that was chosen in the preset usable.
    /// </summary>
    private class ChosenOptionTypeResolver(IOptionTypeResolver inner) : IOptionTypeResolver
    {
        public ScriptOptionType ResolveOptionType(ConditionStateManager csmState, ICoreDelegates coreDelegates)
        {
            var type = inner.ResolveOptionType(csmState, coreDelegates);
            return type == ScriptOptionType.NotUsable ? ScriptOptionType.CouldBeUsable : type;
        }

        public string? ResolveConditionMessage(ConditionStateManager csmState, ICoreDelegates coreDelegates) => null;
    }
}
