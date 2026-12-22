using Avalonia.Controls;
using Avalonia.Controls.Models.TreeDataGrid;
using Avalonia.Threading;
using DynamicData;
using FluentAssertions;
using NexusMods.App.UI.Controls;

namespace NexusMods.UI.Tests.Controls.TreeDataGrid;

public class TreeDataGridAdapterSelectionTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task SwitchingTheViewClearsTheSelection()
    {
        await OnUi(() =>
        {
            using var adapter = new TestAdapter(Provider);
            using var activation = adapter.Activate();
            Dispatcher.UIThread.RunJobs();

            adapter.SelectAll();
            adapter.SelectedModels.Should().HaveCount(2);

            adapter.ViewHierarchical.Value = false;
            Dispatcher.UIThread.RunJobs();

            adapter.SelectedModels.Should().BeEmpty("nothing is selected in the new view");
        });
    }

    [Fact]
    public async Task LeavingThePageClearsTheSelection()
    {
        await OnUi(() =>
        {
            using var adapter = new TestAdapter(Provider);
            var activation = adapter.Activate();
            Dispatcher.UIThread.RunJobs();

            adapter.SelectAll();
            adapter.SelectedModels.Should().HaveCount(2);

            activation.Dispose();
            adapter.SelectedModels.Should().BeEmpty();

            using var secondActivation = adapter.Activate();
            Dispatcher.UIThread.RunJobs();
            adapter.SelectedModels.Should().BeEmpty("nothing is selected when the page is shown again");
        });
    }

    private class TestAdapter(IServiceProvider serviceProvider) : TreeDataGridAdapter<CompositeItemModel<int>, int>(serviceProvider)
    {
        protected override IObservable<IChangeSet<CompositeItemModel<int>, int>> GetRootsObservable(bool viewHierarchical)
        {
            var cache = new SourceCache<int, int>(static key => key);
            cache.AddOrUpdate([1, 2]);
            return cache.Connect().Transform(static key => new CompositeItemModel<int>(key));
        }

        protected override IColumn<CompositeItemModel<int>>[] CreateColumns(bool viewHierarchical)
        {
            var column = new TextColumn<CompositeItemModel<int>, int>("Key", static model => model.Key);
            return [viewHierarchical ? ITreeDataGridItemModel<CompositeItemModel<int>, int>.CreateExpanderColumn(column) : column];
        }
    }
}
