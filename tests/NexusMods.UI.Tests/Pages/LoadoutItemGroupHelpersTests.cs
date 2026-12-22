using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.App.UI.Pages.LoadoutGroupFilesPage;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Sdk.Games;
using NexusMods.UI.Tests.Framework;

namespace NexusMods.UI.Tests.Pages;

public class LoadoutItemGroupHelpersTests(IServiceProvider provider) : AUiTest(provider)
{
    [Theory]
    [InlineData("a.ini", new[] { "a.ini.bak", "bin/x64/b.dll", "bin2/c.dll" })]
    [InlineData("bin", new[] { "a.ini", "a.ini.bak", "bin2/c.dll" })]
    [InlineData("a.ini|bin2/c.dll", new[] { "a.ini.bak", "bin/x64/b.dll" })]
    [InlineData("", new string[0])]
    public async Task RemovesTheFilesAndFoldersAndNothingElse(string toRemove, string[] expected)
    {
        var loadout = await TestLoadouts.Create(Connection, Provider.GetRequiredService<Cyberpunk2077Game>(), GameStore.Unknown);
        var group = await TestLoadouts.CreateGroup(Connection, loadout);
        foreach (var path in new[] { "a.ini", "a.ini.bak", "bin/x64/b.dll", "bin2/c.dll" })
        {
            await TestLoadouts.CreateFile(Connection, group, new GamePath(LocationId.Game, path));
        }

        var gamePaths = toRemove.Split('|').Select(path => new GamePath(LocationId.Game, path)).ToArray();
        await LoadoutItemGroupHelpers.RemoveFilesOrFolders(Connection, [group.LoadoutItemGroupId], gamePaths);

        LoadoutItemGroup.Load(Connection.Db, group.Id).Children
            .OfTypeLoadoutItemWithTargetPath()
            .Select(item => ((GamePath)item.TargetPath).Path.ToString())
            .Should().BeEquivalentTo(expected);
    }
}
