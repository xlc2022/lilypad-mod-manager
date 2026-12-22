using Avalonia.Media;
using FluentAssertions;
using NexusMods.Abstractions.Loadouts.Files.Diff;
using NexusMods.App.UI.Controls.Trees.Common;
using NexusMods.App.UI.Controls.Trees.Files;
using NexusMods.Sdk.Games;

namespace NexusMods.UI.Tests.Controls;

public class FileTreeNodeViewTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task ReusingTheViewForAnotherRow_ShowsOnlyTheNewRow()
    {
        await using var host = await App.GetControl<FileTreeNodeView, FileTreeNodeDesignViewModel, IFileTreeNodeViewModel>();

        await OnUi(() =>
        {
            IFileTreeNodeViewModel removedFolder = new FileTreeNodeDesignViewModel(false, new GamePath(LocationId.Game, "removed"), 0);
            removedFolder.ChangeType = FileChangeType.Removed;
            host.View.ViewModel = removedFolder;

            host.View.FileNameTextBlock.Classes.Should().Contain("Critical");
            host.View.FileNameTextBlock.TextDecorations.Should().BeSameAs(TextDecorations.Strikethrough);
            host.View.EntryIcon.Classes.Should().Contain(FileTreeNodeIconType.ClosedFolder.GetIconClass());

            IFileTreeNodeViewModel unchangedFile = new FileTreeNodeDesignViewModel(true, new GamePath(LocationId.Game, "unchanged.txt"), 0);
            unchangedFile.ChangeType = FileChangeType.None;
            host.View.ViewModel = unchangedFile;

            host.View.FileNameTextBlock.Classes.Should().NotContain("Critical");
            host.View.FileNameTextBlock.TextDecorations.Should().BeNull();
            host.View.EntryIcon.Classes.Should().NotContain("Critical");
            host.View.EntryIcon.Classes.Should().NotContain(FileTreeNodeIconType.ClosedFolder.GetIconClass());
            host.View.EntryIcon.Classes.Should().Contain(unchangedFile.Icon.GetIconClass());
        });
    }
}
