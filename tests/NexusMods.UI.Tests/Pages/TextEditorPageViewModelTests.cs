using System.Reactive.Threading.Tasks;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.App.UI.Dialog;
using NexusMods.App.UI.Dialog.Enums;
using NexusMods.App.UI.Pages.TextEdit;
using NexusMods.App.UI.Resources;
using NexusMods.App.UI.Windows;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.UI.Sdk.Dialog;
using NexusMods.UI.Tests.Framework;
using NSubstitute;

namespace NexusMods.UI.Tests.Pages;

public class TextEditorPageViewModelTests(IServiceProvider provider) : AUiTest(provider)
{
    private readonly IWindowManager _windowManager = Substitute.For<IWindowManager>();

    [Fact]
    public async Task UnsavedEditsSurviveLeavingThePage()
    {
        var (viewModel, _) = await OpenFile("original"u8.ToArray());

        await OnUi(() =>
        {
            viewModel.Document.Text = "edited";
            viewModel.IsModified = true;
        });

        // Another tab is shown, and then this one again
        await OnUi(() => viewModel.Activator.Deactivate());
        await OnUi(() => { viewModel.Activator.Activate(); });
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        await OnUi(() =>
        {
            viewModel.Document.Text.Should().Be("edited");
            viewModel.IsModified.Should().BeTrue();
        });
    }

    [Fact]
    public async Task SavingKeepsTheDocumentAndItsUndoHistory()
    {
        var (viewModel, file) = await OpenFile("original"u8.ToArray());
        var document = viewModel.Document;

        await OnUi(async () =>
        {
            document.Insert(0, "edited ");
            viewModel.IsModified = true;
            await viewModel.SaveCommand.Execute().ToTask();
        });
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        await OnUi(() =>
        {
            viewModel.IsModified.Should().BeFalse();
            viewModel.ErrorMessage.Should().BeEmpty();
            viewModel.Document.Should().BeSameAs(document);
            document.UndoStack.CanUndo.Should().BeTrue();
        });

        (await ReadFile(file)).Should().Equal("edited original"u8.ToArray());
    }

    [Fact]
    public async Task TextTypedWhileSavingStaysUnsaved()
    {
        var (viewModel, file) = await OpenFile("original"u8.ToArray());

        await OnUi(async () =>
        {
            viewModel.Document.Text = "first";
            viewModel.IsModified = true;

            var saving = viewModel.SaveCommand.Execute().ToTask();
            viewModel.Document.Text = "second";
            await saving;
        });
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        await OnUi(() =>
        {
            viewModel.IsModified.Should().BeTrue();
            viewModel.Document.Text.Should().Be("second");
        });

        (await ReadFile(file)).Should().Equal("first"u8.ToArray());
    }

    [Fact]
    public async Task SavingKeepsTheEncoding()
    {
        var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        var (viewModel, file) = await OpenFile([..utf16.Preamble, ..utf16.GetBytes("nuit")]);

        await OnUi(async () =>
        {
            viewModel.Document.Text.Should().Be("nuit");
            viewModel.Document.Text = "été";
            viewModel.IsModified = true;
            await viewModel.SaveCommand.Execute().ToTask();
        });

        (await ReadFile(file)).Should().Equal([..utf16.Preamble, ..utf16.GetBytes("été")]);
    }

    [Fact]
    public async Task FileThatIsNotTextIsNotOpened()
    {
        var viewModel = await Open(await CreateFile([0x63, 0x61, 0x66, 0xE9]));

        await EventuallyOnUi(() => viewModel.ErrorMessage.Should().Be(Language.TextEditorPage_NotUnicodeText));
        await OnUi(() => viewModel.Document.Text.Should().BeEmpty());
    }

    [Fact]
    public async Task TextThatCannotBeSavedIsReported()
    {
        var (viewModel, file) = await OpenFile("original"u8.ToArray());

        await OnUi(async () =>
        {
            // Half of a surrogate pair, which no encoding can store
            viewModel.Document.Text = "\ud800";
            viewModel.IsModified = true;
            await viewModel.SaveCommand.Execute().ToTask();

            viewModel.ErrorMessage.Should().NotBeEmpty();
            viewModel.IsModified.Should().BeTrue();
        });

        (await ReadFile(file)).Should().Equal("original"u8.ToArray());
    }

    [Fact]
    public async Task SavingAFileThatWasRemovedReportsIt()
    {
        var (viewModel, file) = await OpenFile("original"u8.ToArray());

        using (var tx = Connection.BeginTransaction())
        {
            tx.Delete(file.Id, recursive: false);
            await tx.Commit();
        }

        await OnUi(async () =>
        {
            viewModel.Document.Text = "edited";
            viewModel.IsModified = true;
            await viewModel.SaveCommand.Execute().ToTask();

            viewModel.ErrorMessage.Should().Be(Language.TextEditorPage_FileRemoved);
            viewModel.IsModified.Should().BeTrue();
        });

        LoadoutFile.Load(Connection.Db, file.Id).IsValid().Should().BeFalse("saving must not bring back parts of a removed file");
    }

    [Theory]
    [InlineData("Cancel", false, "original")]
    [InlineData("Discard", true, "original")]
    [InlineData("Accept", true, "edited")]
    public async Task ClosingWithUnsavedEditsAsksFirst(string answer, bool isClosed, string expectedContents)
    {
        _windowManager
            .ShowDialog(Arg.Any<IDialog>(), Arg.Any<DialogWindowType>())
            .Returns(Task.FromResult(new StandardDialogResult { ButtonId = GetButtonId(answer) }));

        var (viewModel, file) = await OpenFile("original"u8.ToArray());
        var closed = new TaskCompletionSource();

        await OnUi(() =>
        {
            viewModel.CanClose(closed.SetResult).Should().BeTrue("there is nothing to save");

            viewModel.Document.Text = "edited";
            viewModel.IsModified = true;
            viewModel.CanClose(closed.SetResult).Should().BeFalse("the user has to answer first");
        });

        if (isClosed) await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        else await Task.Delay(TimeSpan.FromMilliseconds(500));

        closed.Task.IsCompleted.Should().Be(isClosed);
        (await ReadFile(file)).Should().Equal(Encoding.UTF8.GetBytes(expectedContents));
        await OnUi(() => viewModel.IsModified.Should().Be(!isClosed));
    }

    private static ButtonDefinitionId GetButtonId(string answer) => answer switch
    {
        "Cancel" => ButtonDefinitionId.Cancel,
        "Accept" => ButtonDefinitionId.Accept,
        _ => ButtonDefinitionId.From(answer),
    };

    private async Task<LoadoutFile.ReadOnly> CreateFile(byte[] contents)
    {
        var hash = contents.xxHash3();
        var size = Size.FromLong(contents.Length);

        var fileStore = Provider.GetRequiredService<IFileStore>();
        using (var streamFactory = new MemoryStreamFactory("config.ini", new MemoryStream(contents)))
        {
            await fileStore.BackupFiles([new ArchivedFileEntry(streamFactory, hash, size)]);
        }

        var loadout = await TestLoadouts.Create(Connection, Provider.GetRequiredService<Cyberpunk2077Game>(), GameStore.Unknown);
        var group = await TestLoadouts.CreateGroup(Connection, loadout);
        return await TestLoadouts.CreateFile(Connection, group, new GamePath(LocationId.Game, "config.ini"), hash, size);
    }

    private async Task<byte[]> ReadFile(LoadoutFile.ReadOnly file)
    {
        var fileStore = Provider.GetRequiredService<IFileStore>();
        await using var stream = await fileStore.GetFileStream(LoadoutFile.Load(Connection.Db, file.Id).Hash);
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        return bytes.ToArray();
    }

    private async Task<TextEditorPageViewModel> Open(LoadoutFile.ReadOnly file)
    {
        return await OnUi(() =>
        {
            var viewModel = ActivatorUtilities.CreateInstance<TextEditorPageViewModel>(Provider, _windowManager);
            viewModel.Context = new TextEditorPageContext
            {
                FileId = file.LoadoutFileId,
                FilePath = "config.ini",
                IsReadOnly = false,
            };
            viewModel.Activator.Activate();
            return Task.FromResult(viewModel);
        });
    }

    private async Task<(TextEditorPageViewModel, LoadoutFile.ReadOnly)> OpenFile(byte[] contents)
    {
        var file = await CreateFile(contents);
        var viewModel = await Open(file);
        await EventuallyOnUi(() => viewModel.Document.FileName.Should().Be("config.ini"));
        return (viewModel, file);
    }
}
