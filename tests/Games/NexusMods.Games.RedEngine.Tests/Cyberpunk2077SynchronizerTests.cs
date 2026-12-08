using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

using NexusMods.Sdk.Settings;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.Sdk.Games;

namespace NexusMods.Games.RedEngine.Tests;

public class Cyberpunk2077SynchronizerTests(IServiceProvider serviceProvider) : AGameTest<Cyberpunk2077.Cyberpunk2077Game>(serviceProvider)
{

    [Fact]
    public async Task ContentIsIgnoredWhenSettingIsSet()
    {
        // Get the settings
        var settings = ServiceProvider.GetRequiredService<ISettingsManager>().Get<Cyberpunk2077Settings>();
        settings.DoFullGameBackup = false;
        
        // Setup the paths we want to edit, one will be in the `Content` folder, thus not backed up
        var ignoredGamePath = new GamePath(LocationId.Game, "archive/pc/content/foo.dat");
        var notIgnoredGamePath = new GamePath(LocationId.Game, "foo.dat");
        
        // Check if the paths are ignored
        Synchronizer.IsIgnoredBackupPath(ignoredGamePath).Should().BeTrue("The setting is now disabled");
        Synchronizer.IsIgnoredBackupPath(notIgnoredGamePath).Should().BeFalse("The setting is now disabled");
        
        // Now disable the ignore setting
        settings.DoFullGameBackup = true;
        Synchronizer.IsIgnoredBackupPath(ignoredGamePath).Should().BeFalse("The setting is now disabled");
        Synchronizer.IsIgnoredBackupPath(notIgnoredGamePath).Should().BeFalse("The setting is now disabled");
    }

    [Fact]
    public void ACollectionsArchiveOrderBecomesTheModList()
    {
        var game = (Cyberpunk2077Game)Game;
        var files = game.CollectionLoadOrderFiles(new Dictionary<string, IReadOnlyList<string>>
        {
            [Cyberpunk2077Game.ArchiveLoadOrderId] = ["b.archive", "a.archive"],
            ["cyberpunk2077-redmod"] = ["SomeREDmod"],
        });

        files.Should().ContainSingle();
        files[0].Path.Should().Be(new GamePath(LocationId.Game, "archive/pc/mod/modlist.txt"));
        files[0].Text.Should().Be("b.archive\r\na.archive");
    }

    [Fact]
    public void AnAlphabeticalArchiveOrderNeedsNoModList()
    {
        var game = (Cyberpunk2077Game)Game;
        game.CollectionLoadOrderFiles(new Dictionary<string, IReadOnlyList<string>>
        {
            [Cyberpunk2077Game.ArchiveLoadOrderId] = ["a.archive", "b.archive"],
        }).Should().BeEmpty();
        game.CollectionLoadOrderFiles(new Dictionary<string, IReadOnlyList<string>>()).Should().BeEmpty();
    }
}
