using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Abstractions.GuidedInstallers;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.FOMOD.CoreDelegates;
using NexusMods.Games.RedEngine;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;
using static NexusMods.Games.FOMOD.Tests.TestGuidedInstaller;

namespace NexusMods.Games.FOMOD.Tests;

/// <summary>
/// Installs mods with generated scripts through the installer the game shares between all installations.
/// </summary>
public class FomodChoicesTests(ITestOutputHelper outputHelper) : ALibraryArchiveInstallerTests<FomodChoicesTests, Cyberpunk2077Game>(outputHelper)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private readonly TestGuidedInstaller _ui = new();

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        ConfigOptions.RegisterNullGuidedInstaller = false;
        return base.AddServices(services)
            .AddSingleton<IGuidedInstaller>(_ui)
            .AddSingleton<IInstallerWarningReporter>(_ui)
            .AddRedEngineGames()
            .AddUniversalGameLocator<Cyberpunk2077Game>(new Version("1.6.1"));
    }

    #region Scripts

    private const string ConfigStart = "<config xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:noNamespaceSchemaLocation=\"http://qconsulting.ca/fo3/ModConfig5.0.xsd\"><moduleName>Mod</moduleName>";

    private Task<LibraryArchive.ReadOnly> AddMod(string script, params string[] files) =>
        AddMod(Encoding.UTF8.GetBytes($"{ConfigStart}{script}</config>"), files);

    private async Task<LibraryArchive.ReadOnly> AddMod(byte[] script, params string[] files)
    {
        await using var file = TemporaryFileManager.CreateFile();
        {
            await using var stream = file.Path.Create();
            await using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
            Add("fomod/ModuleConfig.xml", script);
            foreach (var path in files) Add(path, Encoding.UTF8.GetBytes(path));

            void Add(string name, byte[] content)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(content);
            }
        }

        return await RegisterLocalArchive(file);
    }

    private static string Steps(params string[] steps) => $"<installSteps order=\"Explicit\">{string.Concat(steps)}</installSteps>";

    private static string Step(string name, params string[] groups) => StepIf(name, "", groups);

    private static string StepIf(string name, string condition, params string[] groups) =>
        $"<installStep name=\"{name}\">{(condition == "" ? "" : $"<visible>{condition}</visible>")}<optionalFileGroups order=\"Explicit\">{string.Concat(groups)}</optionalFileGroups></installStep>";

    private static string Group(string name, string type, params string[] options) =>
        $"<group name=\"{name}\" type=\"{type}\"><plugins order=\"Explicit\">{string.Concat(options)}</plugins></group>";

    /// <summary>
    /// An option that installs the file `name.txt`.
    /// </summary>
    private static string Option(string name, string type = "Optional", string? file = null, string flag = "") =>
        OptionWithType(name, $"<type name=\"{type}\"/>", file, flag);

    /// <summary>
    /// An option whose type is <paramref name="type"/> if a file has the given state, and <paramref name="defaultType"/> otherwise.
    /// </summary>
    private static string OptionIf(string name, string file, string state, string type, string defaultType = "Optional") => OptionWithType(name,
        $"<dependencyType><defaultType name=\"{defaultType}\"/><patterns><pattern><dependencies><fileDependency file=\"{file}\" state=\"{state}\"/></dependencies><type name=\"{type}\"/></pattern></patterns></dependencyType>");

    private static string OptionWithType(string name, string type, string? file = null, string flag = "") =>
        $"<plugin name=\"{name}\"><description>d</description>"
        + (flag == "" ? "" : $"<conditionFlags><flag name=\"{flag}\">On</flag></conditionFlags>")
        + $"<files>{file ?? File($"{name}.txt")}</files><typeDescriptor>{type}</typeDescriptor></plugin>";

    private static string File(string source, string? destination = null, int priority = 0) =>
        $"<file source=\"{source}\" destination=\"{destination ?? source}\" priority=\"{priority}\"/>";

    private static FomodOption SavedStep(string name, params FomodGroup[] groups) => new() { name = name, groups = groups };

    private static FomodGroup SavedGroup(string name, params string[] choices) =>
        new() { name = name, choices = choices.Select(static choice => new FomodChoice { name = choice }).ToArray() };

    #endregion

    /// <summary>
    /// Returns the installed paths.
    /// </summary>
    private async Task<string[]> Install(LoadoutId loadoutId, LibraryArchive.ReadOnly archive, FomodOption[]? choices = null, LoadoutItemGroupId? parent = null)
    {
        var group = await InstallGroup(loadoutId, archive, choices, parent);
        return group.Children.Select(static child => ((GamePath)child.ToLoadoutItemWithTargetPath().TargetPath).Path.ToString()).Order().ToArray();
    }

    private async Task<LoadoutItemGroup.ReadOnly> InstallGroup(LoadoutId loadoutId, LibraryArchive.ReadOnly archive, FomodOption[]? choices = null, LoadoutItemGroupId? parent = null)
    {
        var installer = Game.LibraryItemInstallers.OfType<FomodXmlInstaller>().Single();

        using var tx = Connection.BeginTransaction();
        var id = tx.TempId();
        var item = parent is null
            ? new LoadoutItem.New(tx, id) { Name = "Mod", LoadoutId = loadoutId }
            : new LoadoutItem.New(tx, id) { Name = "Mod", LoadoutId = loadoutId, ParentId = parent.Value };
        var group = new LoadoutItemGroup.New(tx, id) { IsGroup = true, LoadoutItem = item };

        var result = await installer.ExecuteAsync(archive, group, tx, Loadout.Load(Connection.Db, loadoutId), choices, CancellationToken.None).AsTask().WaitAsync(Timeout);
        result.IsSuccess.Should().BeTrue();
        return (await tx.Commit()).Remap(group);
    }

    [Fact]
    public async Task ParallelInstallationsWithSavedChoicesDontMix()
    {
        const int mods = 12;
        var archives = new List<LibraryArchive.ReadOnly>();
        for (var mod = 0; mod < mods; mod++)
        {
            archives.Add(await AddMod(
                Steps(Enumerable.Range(0, 3).Select(step => Step($"S{step}", Group("G", "SelectExactlyOne", Option($"{mod}-{step}-a"), Option($"{mod}-{step}-b")))).ToArray()),
                Enumerable.Range(0, 3).SelectMany(step => new[] { $"{mod}-{step}-a.txt", $"{mod}-{step}-b.txt" }).ToArray()
            ));
        }

        var loadout = await CreateLoadout();

        await Parallel.ForEachAsync(Enumerable.Range(0, mods * 4), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, _) =>
        {
            var mod = i % mods;
            var choices = Enumerable.Range(0, 3).Select(step => SavedStep($"S{step}", SavedGroup("G", $"{mod}-{step}-b"))).ToArray();
            var installed = await Install(loadout, archives[mod], choices);
            installed.Should().Equal($"{mod}-0-b.txt", $"{mod}-1-b.txt", $"{mod}-2-b.txt");
        });

        _ui.ShownSteps.Should().BeEmpty();
    }

    [Fact]
    public async Task AsksForChoicesAfterAnInstallationWithSavedOnes()
    {
        var archive = await AddMod(Steps(Step("S", Group("G", "SelectExactlyOne", Option("a"), Option("b")))), "a.txt", "b.txt");
        var loadout = await CreateLoadout();

        (await Install(loadout, archive, [SavedStep("S", SavedGroup("G", "b"))])).Should().Equal("b.txt");
        _ui.ShownSteps.Should().BeEmpty();

        (await Install(loadout, archive)).Should().Equal("a.txt");
        _ui.ShownSteps.Should().ContainSingle();
    }

    [Fact]
    public async Task ShowsOneWindowAfterAnother()
    {
        var first = await AddMod(Steps(Step("first", Group("G", "SelectAny", Option("1a"), Option("1b")))), "1a.txt", "1b.txt");
        var second = await AddMod(Steps(Step("second", Group("G", "SelectAny", Option("2a"), Option("2b")))), "2a.txt", "2b.txt");
        var loadout = await CreateLoadout();

        var isFirstShown = new TaskCompletionSource();
        var firstChoice = new TaskCompletionSource<UserChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Choose = step =>
        {
            if (step.Name == "second") return Task.FromResult(Next(Named(step, "2b")));
            isFirstShown.SetResult();
            return firstChoice.Task;
        };

        var firstInstallation = Install(loadout, first);
        await isFirstShown.Task.WaitAsync(Timeout);
        var secondInstallation = Install(loadout, second);

        await Task.Delay(500);
        secondInstallation.IsCompleted.Should().BeFalse();
        _ui.ShownSteps.Should().ContainSingle();

        firstChoice.SetResult(Next(Named(_ui.ShownSteps[0], "1b")));
        (await firstInstallation).Should().Equal("1b.txt");
        (await secondInstallation).Should().Equal("2b.txt");
        _ui.MaxOpenWindows.Should().Be(1);
    }

    [Fact]
    public async Task ClosingTheWindowCancelsOnlyThatInstallation()
    {
        var archive = await AddMod(Steps(Step("S", Group("G", "SelectExactlyOne", Option("a")))), "a.txt");
        var loadout = await CreateLoadout();

        _ui.Choose = static _ => Task.FromResult(Cancel());
        var act = () => Install(loadout, archive);
        await act.Should().ThrowAsync<OperationCanceledException>();

        _ui.Choose = static step => Task.FromResult(Next(SelectedByDefault(step)));
        (await Install(loadout, archive)).Should().Equal("a.txt");
    }

    [Theory]
    [InlineData("SelectAny")]
    [InlineData("SelectAtMostOne")]
    public async Task DoesNotInstallUntickedRecommendedOption(string groupType)
    {
        var archive = await AddMod(Steps(Step("S", Group("G", groupType, Option("recommended", "Recommended"), Option("other"), Option("another")))), "recommended.txt", "other.txt", "another.txt");
        var loadout = await CreateLoadout();

        _ui.Choose = static _ => Task.FromResult(Next());
        (await Install(loadout, archive)).Should().BeEmpty();
        _ui.ShownSteps.Single().Groups.Single().Options.Select(static option => option.IsSelected).Should().Equal(true, false, false);

        (await Install(loadout, archive, [SavedStep("S", SavedGroup("G"))])).Should().BeEmpty();
    }

    [Fact]
    public async Task MatchesSavedChoicesOfStepsAfterHiddenOne()
    {
        var archive = await AddMod(Steps(
            Step("S1", Group("G", "SelectExactlyOne", Option("a"), Option("b", flag: "f"))),
            StepIf("S2", "<flagDependency flag=\"f\" value=\"On\"/>", Group("G", "SelectExactlyOne", Option("c"), Option("d"))),
            Step("S3", Group("G", "SelectExactlyOne", Option("e"), Option("f")))
        ), "a.txt", "b.txt", "c.txt", "d.txt", "e.txt", "f.txt");

        var installed = await Install(await CreateLoadout(), archive, [
            SavedStep("S1", SavedGroup("G", "a")),
            SavedStep("S2", SavedGroup("G")),
            SavedStep("S3", SavedGroup("G", "f")),
        ]);

        installed.Should().Equal("a.txt", "f.txt");
    }

    [Fact]
    public async Task UsesTheDefaultOfAPageThatWasHiddenWhereTheChoicesWereSaved()
    {
        var archive = await AddMod(Steps(StepIf("S", "<fileDependency file=\"other.txt\" state=\"Missing\"/>",
            Group("One", "SelectExactlyOne", Option("a"), Option("b", "Recommended")),
            Group("Any", "SelectAny", Option("c", "Recommended"))
        )), "a.txt", "b.txt", "c.txt");

        var installed = await Install(await CreateLoadout(), archive, [SavedStep("S", SavedGroup("One"), SavedGroup("Any"))]);
        installed.Should().Equal("b.txt");
    }

    [Fact]
    public async Task RefusesSavedChoicesOfAnotherInstaller()
    {
        var archive = await AddMod(Steps(Step("S", Group("G", "SelectAny", Option("a")))), "a.txt");
        var loadout = await CreateLoadout();

        FomodOption[][] wrongChoices =
        [
            [],
            [SavedStep("other", SavedGroup("G", "a"))],
            [SavedStep("S", SavedGroup("other", "a"))],
            [SavedStep("S", SavedGroup("G", "other"))],
        ];

        foreach (var choices in wrongChoices)
        {
            var act = () => Install(loadout, archive, choices);
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("The saved choices don't fit*");
        }
    }

    [Fact]
    public async Task KeepsSavedChoicesOfGroupsWithTheSameNameApart()
    {
        var archive = await AddMod(Steps(Step("S",
            Group("Pick", "SelectExactlyOne", Option("Yes", file: File("yes1.txt")), Option("No", file: File("no1.txt"))),
            Group("Pick", "SelectExactlyOne", Option("Yes", file: File("yes2.txt")), Option("No", file: File("no2.txt")))
        )), "yes1.txt", "no1.txt", "yes2.txt", "no2.txt");

        var installed = await Install(await CreateLoadout(), archive, [SavedStep("S", SavedGroup("Pick", "Yes"), SavedGroup("Pick", "No"))]);
        installed.Should().Equal("no2.txt", "yes1.txt");
    }

    [Fact]
    public async Task InstallsTheRestWhenFilesAreMissing()
    {
        var archive = await AddMod($"<requiredInstallFiles>{File("here.txt")}{File("gone.txt")}</requiredInstallFiles>", "here.txt");

        (await Install(await CreateLoadout(), archive)).Should().Equal("here.txt");
        _ui.Problems.Should().ContainSingle().Which.Should().Contain("gone.txt");
    }

    [Fact]
    public async Task OptionsOfSelectAllGroupAreRequired()
    {
        var archive = await AddMod(Steps(Step("S", Group("G", "SelectAll", Option("a"), Option("b")))), "a.txt", "b.txt");

        _ui.Choose = static step => Task.FromResult(Next(Named(step, "a")));
        (await Install(await CreateLoadout(), archive)).Should().Equal("a.txt", "b.txt");

        _ui.ShownSteps.Single().Groups.Single().Options.Should().AllSatisfy(static option =>
        {
            option.Type.Should().Be(OptionType.Required);
            option.IsSelected.Should().BeTrue();
        });
    }

    [Fact]
    public async Task RemembersChoicesWhenGoingBack()
    {
        var archive = await AddMod(Steps(
            Step("S1", Group("One", "SelectExactlyOne", Option("a"), Option("b")), Group("Any", "SelectAny", Option("c", "Recommended"), Option("d"))),
            Step("S2", Group("G", "SelectAny", Option("e")))
        ), "a.txt", "b.txt", "c.txt", "d.txt", "e.txt");

        _ui.Choose = step => Task.FromResult(_ui.ShownSteps.Count switch
        {
            1 => Next(Named(step, "b")),
            2 => Previous(),
            _ => Next(SelectedByDefault(step)),
        });

        (await Install(await CreateLoadout(), archive)).Should().Equal("b.txt");
        _ui.ShownSteps.Select(static step => step.Name).Should().Equal("S1", "S2", "S1", "S2");
        _ui.ShownSteps[2].Groups.SelectMany(static group => group.Options).Where(static option => option.IsSelected).Select(static option => option.Name).Should().Equal("b");
    }

    [Fact]
    public async Task ConditionsSeeTheFilesOfTheLoadout()
    {
        var loadout = await CreateLoadout();
        await Install(loadout, await AddMod($"<requiredInstallFiles>{File("enabled.txt", "archive/pc/mod/Enabled.archive")}</requiredInstallFiles>", "enabled.txt"));
        var disabled = await InstallGroup(loadout, await AddMod($"<requiredInstallFiles>{File("disabled.txt")}</requiredInstallFiles>", "disabled.txt"));
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(disabled.Id, LoadoutItem.Disabled, Null.Instance);
            await tx.Commit();
        }

        string[] files = ["archive\\pc\\mod\\enabled.archive", "disabled.txt", "missing.txt"];
        string[] states = ["Active", "Inactive", "Missing"];
        var options = files.SelectMany(file => states.Select(state => OptionIf($"{file.Split('\\')[^1]} {state}", file, state, "Recommended").Replace($"{file.Split('\\')[^1]} {state}.txt", "any.txt"))).ToArray();
        await Install(loadout, await AddMod(Steps(Step("S", Group("G", "SelectAny", options))), "any.txt"));

        _ui.ShownSteps.Single().Groups.Single().Options.Where(static option => option.IsSelected).Select(static option => option.Name)
            .Should().Equal("enabled.archive Active", "disabled.txt Inactive", "missing.txt Missing");
    }

    [Fact]
    public async Task SavedChoicesDontDependOnModsThatArentInstalledYet()
    {
        var archive = await AddMod(
            "<moduleDependencies><fileDependency file=\"later.txt\" state=\"Active\"/></moduleDependencies>"
            + Steps(StepIf("S", "<fileDependency file=\"later.txt\" state=\"Active\"/>", Group("G", "SelectAny",
                OptionIf("patch", "later.txt", "Active", "Optional", defaultType: "NotUsable"),
                OptionIf("other", "later.txt", "Active", "Optional", defaultType: "NotUsable")
            ))),
            "patch.txt", "other.txt"
        );

        var installed = await Install(await CreateLoadout(), archive, [SavedStep("S", SavedGroup("G", "patch"))]);
        installed.Should().Equal("patch.txt");
    }

    [Fact]
    public async Task FilesOfTheCollectionBeingInstalledCountAsActive()
    {
        var loadout = await CreateLoadout();
        LoadoutItemGroupId collection;
        using (var tx = Connection.BeginTransaction())
        {
            var group = new LoadoutItemGroup.New(tx, out var id)
            {
                IsGroup = true,
                LoadoutItem = new LoadoutItem.New(tx, id) { Name = "Collection", LoadoutId = loadout, IsDisabled = true },
            };
            collection = (await tx.Commit()).Remap(group).LoadoutItemGroupId;
        }

        await Install(loadout, await AddMod($"<requiredInstallFiles>{File("base.txt")}</requiredInstallFiles>", "base.txt"), parent: collection);
        var archive = await AddMod(Steps(Step("S", Group("G", "SelectAny", OptionIf("patch", "base.txt", "Active", "Recommended")))), "patch.txt");

        (await Install(loadout, archive)).Should().BeEmpty();
        (await Install(loadout, archive, parent: collection)).Should().Equal("patch.txt");
    }

    [Fact]
    public async Task UnknownGameVersionIsReportedAndDoesNotBlock()
    {
        // The game folder of the test has no executable to read the version from
        var archive = await AddMod($"<moduleDependencies><gameDependency version=\"2.0\"/></moduleDependencies><requiredInstallFiles>{File("a.txt")}</requiredInstallFiles>", "a.txt");

        (await Install(await CreateLoadout(), archive)).Should().Equal("a.txt");
        _ui.WasGameVersionUnknown.Should().BeTrue();
    }

    [Theory]
    [InlineData("2.31", "2.31.0.0")]
    [InlineData("2.12a", "2.12.0.0")]
    [InlineData("1.6.1170", "1.6.1170.0")]
    [InlineData("1.6.1170.0.8", "1.6.1170.0")]
    public async Task GivesScriptsTheGameVersionWithFourNumbers(string version, string expected)
    {
        var context = new ContextDelegates(NullLogger<ContextDelegates>.Instance, () => version);
        (await context.GetCurrentGameVersion()).Should().Be(expected);
        context.WasUnknownGameVersionRequested.Should().BeFalse();
    }

    [Fact]
    public async Task UsesSavedChoicesWhileThePoolIsBusy()
    {
        var archive = await AddMod(
            Steps(Enumerable.Range(0, 3).Select(static step => Step($"S{step}", Group("G", "SelectAny", Option($"{step}a"), Option($"{step}b")))).ToArray()),
            Enumerable.Range(0, 3).SelectMany(static step => new[] { $"{step}a.txt", $"{step}b.txt" }).ToArray()
        );
        var loadout = await CreateLoadout();

        using var stop = new CancellationTokenSource();
        for (var i = 0; i < 40; i++)
        {
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    Thread.Sleep(50);
                    await Task.Yield();
                }
            });
        }

        try
        {
            for (var i = 0; i < 3; i++)
            {
                var installed = await Install(loadout, archive, [SavedStep("S0", SavedGroup("G", "0b")), SavedStep("S1", SavedGroup("G", "1b")), SavedStep("S2", SavedGroup("G", "2b"))]);
                installed.Should().Equal("0b.txt", "1b.txt", "2b.txt");
            }
        }
        finally
        {
            await stop.CancelAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HigherPriorityWinsForPathsWithDifferentCase(bool baseFirst)
    {
        var options = new[]
        {
            Option("base", "Required", File("base/a.reds", "r6/scripts/a.reds")),
            Option("patch", "Required", File("patch/a.reds", "r6/Scripts/a.reds", priority: 5)),
        };
        if (!baseFirst) options = options.Reverse().ToArray();

        var archive = await AddMod(Steps(Step("S", Group("G", "SelectAny", options))), "base/a.reds", "patch/a.reds");
        var group = await InstallGroup(await CreateLoadout(), archive);

        var file = group.Children.Should().ContainSingle().Which.ToLoadoutItemWithTargetPath().ToLoadoutFile();
        await using var stream = await ServiceProvider.GetRequiredService<IFileStore>().GetFileStream(file.Hash);
        using var reader = new StreamReader(stream);
        (await reader.ReadToEndAsync()).Should().Be("patch/a.reds");
    }

    [Theory]
    [InlineData("ISO-8859-1", "ISO-8859-1", '"')]
    [InlineData("windows-1252", "windows-1252", '\'')]
    // Names the wrong encoding, which other mod managers don't mind
    [InlineData("windows-1252", "utf-8", '"')]
    [InlineData("utf-16", "utf-16", '"')]
    public async Task ReadsScriptsInOtherEncodings(string declared, string actual, char quote)
    {
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(actual) ?? Encoding.GetEncoding(actual);
        var script = encoding.GetBytes($"<?xml version=\"1.0\" encoding={quote}{declared}{quote}?>{ConfigStart}<requiredInstallFiles>{File("grün.txt")}</requiredInstallFiles></config>");

        var archive = await AddMod(script, "grün.txt");
        (await Install(await CreateLoadout(), archive)).Should().Equal("grün.txt");
    }
}
