using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.App.UI.Controls;
using NexusMods.App.UI.Pages.LoadoutGroupFilesPage;
using NexusMods.App.UI.Windows;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Sdk.Games;
using NexusMods.UI.Tests.Framework;
using NSubstitute;
using R3;

namespace NexusMods.UI.Tests.Pages;

public class LoadoutGroupFilesViewModelTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task EverySelectedFileIsRemoved()
    {
        var loadout = await TestLoadouts.Create(Connection, Provider.GetRequiredService<Cyberpunk2077Game>(), GameStore.Unknown);
        var group = await TestLoadouts.CreateGroup(Connection, loadout);
        foreach (var path in new[] { "a.ini", "a.ini.bak", "bin/x64/b.dll", "bin2/c.dll" })
        {
            await TestLoadouts.CreateFile(Connection, group, new GamePath(LocationId.Game, path));
        }

        await OnUi(() =>
        {
            var viewModel = ActivatorUtilities.CreateInstance<LoadoutGroupFilesViewModel>(Provider, Substitute.For<IWindowManager>());
            viewModel.Activator.Activate();
            viewModel.Context = new LoadoutGroupFilesPageContext { GroupIds = [group.LoadoutItemGroupId], IsReadOnly = false };

            foreach (var path in new[] { "a.ini", "bin" })
            {
                viewModel.FileTreeAdapter!.SelectedModels.Add(new CompositeItemModel<GamePath>(new GamePath(LocationId.Game, path)));
            }

            viewModel.RemoveCommand.Execute(Unit.Default);
        });

        await Eventually(() => LoadoutItemGroup.Load(Connection.Db, group.Id).Children
            .OfTypeLoadoutItemWithTargetPath()
            .Select(item => ((GamePath)item.TargetPath).Path.ToString())
            .Should().BeEquivalentTo("a.ini.bak", "bin2/c.dll"));
    }
}
