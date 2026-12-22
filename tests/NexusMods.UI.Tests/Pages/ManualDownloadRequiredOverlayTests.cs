using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FluentAssertions;
using NexusMods.Abstractions.Library;
using NexusMods.Abstractions.Library.Jobs;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.App.UI;
using NexusMods.App.UI.Pages.CollectionDownload;
using NexusMods.Paths;
using NexusMods.Sdk.Hashes;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.NexusModsApi;
using NexusMods.UI.Tests.Framework;
using NSubstitute;
using R3;

namespace NexusMods.UI.Tests.Pages;

public class ManualDownloadRequiredOverlayTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task AFileThatCannotBeReadCanBeTriedAgain()
    {
        var download = await CreateDownload();

        var avaloniaInterop = Substitute.For<IAvaloniaInterop>();
        avaloniaInterop.OpenFilePickerAsync(Arg.Any<FilePickerOpenOptions>()).Returns(Task.FromResult(new[] { FileSystem.Shared.FromUnsanitizedFullPath("/downloads/mod.zip") }));

        var libraryService = Substitute.For<ILibraryService>();
        libraryService.AddLocalFile(Arg.Any<AbsolutePath>()).Returns<NexusMods.Sdk.Jobs.IJobTask<IAddLocalFile, LocalFile.ReadOnly>>(_ => throw new IOException("The file is used by another program"));

        var mappingCache = Substitute.For<IGameDomainToGameIdMappingCache>();
        mappingCache[Arg.Any<NexusModsGameId>()].Returns(GameDomain.From("cyberpunk2077"));

        var serviceProvider = new OverridingServiceProvider(Provider)
            .With(avaloniaInterop)
            .With(libraryService)
            .With(mappingCache);

        ManualDownloadRequiredOverlayViewModel viewModel = null!;
        ManualDownloadRequiredOverlayView view = null!;
        Window window = null!;

        await OnUi(() =>
        {
            viewModel = new ManualDownloadRequiredOverlayViewModel(serviceProvider, download);
            view = new ManualDownloadRequiredOverlayView { ViewModel = viewModel };
            window = new Window { Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            viewModel.CommandAddFile.Execute(Unit.Default);
        });

        await EventuallyOnUi(() =>
        {
            viewModel.IsCheckingFile.Should().BeFalse();
            view.FindControl<Control>("UnreadablePanel")!.IsVisible.Should().BeTrue();
            view.FindControl<TextBlock>("UnreadableTextBlock")!.Text.Should().Be("The file is used by another program");
            view.FindControl<Button>("ButtonTryAgain")!.IsVisible.Should().BeTrue();
        });

        await OnUi(() =>
        {
            viewModel.CommandTryAgain.Execute(Unit.Default);
            Dispatcher.UIThread.RunJobs();
            view.FindControl<Control>("UnreadablePanel")!.IsVisible.Should().BeFalse();
            view.FindControl<Button>("ButtonAddFile")!.IsVisible.Should().BeTrue();
            window.Close();
        });
    }

    private async Task<CollectionDownloadExternal.ReadOnly> CreateDownload()
    {
        using var tx = Connection.BeginTransaction();

        var user = tx.TempId();
        tx.Add(user, User.Name, "curator");
        tx.Add(user, User.NexusId, 4242UL);

        var collection = tx.TempId();
        tx.Add(collection, CollectionMetadata.CollectionId, CollectionId.From(4242));
        tx.Add(collection, CollectionMetadata.Slug, CollectionSlug.From("manual"));
        tx.Add(collection, CollectionMetadata.Name, "Collection");
        tx.Add(collection, CollectionMetadata.GameId, NexusModsGameId.From(3333));
        tx.Add(collection, CollectionMetadata.Author, user);

        var revision = tx.TempId();
        tx.Add(revision, CollectionRevisionMetadata.RevisionId, RevisionId.From(4242));
        tx.Add(revision, CollectionRevisionMetadata.RevisionNumber, RevisionNumber.From(1));
        tx.Add(revision, CollectionRevisionMetadata.Collection, collection);

        var download = tx.TempId();
        tx.Add(download, CollectionDownload.CollectionRevision, revision);
        tx.Add(download, CollectionDownload.Name, "Mod");
        tx.Add(download, CollectionDownload.IsOptional, false);
        tx.Add(download, CollectionDownload.ArrayIndex, 0);
        tx.Add(download, CollectionDownloadExternal.Md5, Md5Value.From(new byte[16]));
        tx.Add(download, CollectionDownloadExternal.Size, Size.One);
        tx.Add(download, CollectionDownloadExternal.Uri, new Uri("https://example.org/mod.zip"));

        var result = await tx.Commit();
        return CollectionDownloadExternal.Load(result.Db, result[download]);
    }
}
