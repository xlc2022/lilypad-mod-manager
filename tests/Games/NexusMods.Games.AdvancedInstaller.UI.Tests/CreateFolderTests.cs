using System.Reactive.Linq;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Games.AdvancedInstaller.UI.SelectLocation;
using NexusMods.Games.RedEngine;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Paths.Trees;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Library;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.Games.AdvancedInstaller.UI.Tests;

public class CreateFolderTests(ITestOutputHelper outputHelper) : ALibraryArchiveInstallerTests<CreateFolderTests, Cyberpunk2077Game>(outputHelper)
{
    protected override IServiceCollection AddServices(IServiceCollection services) => base.AddServices(services)
        .AddRedEngineGames()
        .AddUniversalGameLocator<Cyberpunk2077Game>(new Version("1.6.1"));

    [Theory]
    [InlineData("mod", "mod")]
    [InlineData("  mod  ", "mod")]
    [InlineData("archive\\pc\\mod", "archive/pc/mod")]
    [InlineData("/archive/pc//mod/", "archive/pc/mod")]
    [InlineData("v1.0", "v1.0")]
    [InlineData("", "")]
    [InlineData("\\", "")]
    [InlineData(".", "")]
    [InlineData("..", "")]
    [InlineData("..\\outside", "")]
    [InlineData("a/../../outside", "")]
    public void CleansUpTheTypedName(string input, string expected)
    {
        var entry = new SelectableTreeEntryViewModel(
            new GamePath(LocationId.Game, ISelectableTreeEntryViewModel.CreateFolderEntryName),
            SelectableDirectoryNodeStatus.Editing
        )
        {
            InputText = input,
        };

        entry.GetSanitizedInput().ToString().Should().Be(expected);
    }

    [Fact]
    public async Task CreatesNestedFolders()
    {
        var archive = await AddFromPaths("file.txt");
        var loadout = await CreateLoadout();

        var body = new BodyViewModel(new DeploymentData(), "Mod", LibraryArchiveTree.Create(archive), loadout);
        using var activation = body.Activator.Activate();
        var tree = body.SelectLocationViewModel;

        var createFolder = tree.TreeEntriesCache.Lookup(new GamePath(LocationId.Game, ISelectableTreeEntryViewModel.CreateFolderEntryName)).Value;
        createFolder.InputText = "archive\\pc\\mod";
        using (createFolder.Activator.Activate()) await createFolder.SaveCreatedFolderCommand.Execute();

        foreach (var path in new[] { "archive", "archive/pc", "archive/pc/mod" })
        {
            var node = tree.TreeRoots.GetTreeNode(new GamePath(LocationId.Game, path));
            node.HasValue.Should().BeTrue();
            node.Value.Item.Status.Should().Be(SelectableDirectoryNodeStatus.Created);
        }

        tree.TreeRoots.Should().OnlyContain(static root => root.Item.IsRoot);
    }
}
