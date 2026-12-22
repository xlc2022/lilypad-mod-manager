using System.Diagnostics;
using System.IO.Hashing;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using AvaloniaEdit.Document;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.GC;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Sdk.Settings;
using NexusMods.App.UI.Dialog;
using NexusMods.App.UI.Dialog.Enums;
using NexusMods.App.UI.Extensions;
using NexusMods.App.UI.Settings;
using NexusMods.App.UI.Windows;
using NexusMods.App.UI.WorkspaceSystem;
using NexusMods.UI.Sdk.Dialog;
using NexusMods.UI.Sdk.Dialog.Enums;
using NexusMods.UI.Sdk.Icons;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.Query;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Library;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using TextMateSharp.Grammars;
using Hash = NexusMods.Hashing.xxHash3.Hash;
using Language = NexusMods.App.UI.Resources.Language;
using ObservableExtensions = R3.ObservableExtensions;

namespace NexusMods.App.UI.Pages.TextEdit;

[UsedImplicitly]
public class TextEditorPageViewModel : APageViewModel<ITextEditorPageViewModel>, ITextEditorPageViewModel
{
    [Reactive] public TextEditorPageContext? Context { get; set; }

    [Reactive] public bool IsReadOnly { get; set; } = true;

    [Reactive] public bool IsModified { get; set; }

    [Reactive] public string ErrorMessage { get; private set; } = string.Empty;

    private static readonly TextDocument EmptyDocument = new(new StringTextSource("")) { FileName = "empty.txt" };
    [Reactive] public TextDocument Document { get; set; } = EmptyDocument;

    public ReactiveCommand<Unit, Unit> SaveCommand { get; }
    private readonly ReactiveCommand<TextEditorPageContext, LoadResult> _loadFileCommand;

    /// <summary>
    /// Larger files are refused, because the whole text is kept in memory.
    /// </summary>
    internal static readonly Size MaxFileSize = Size.MB * 32;

    /// <param name="Contents">The new contents, or null if the shown ones are still right or can't be loaded.</param>
    /// <param name="ErrorMessage">Why the contents can't be loaded, or an empty string.</param>
    private record LoadResult(TextEditorPageContext Context, Hash Hash, TextFileContents? Contents, string ErrorMessage = "");

    private readonly ILogger _logger;

    // What the document was loaded from, or last saved as
    private TextEditorPageContext? _loadedContext;
    private Hash _loadedHash;
    private TextFileContents? _loadedContents;

    [Reactive] public ThemeName Theme { get; set; }

    [Reactive] public double FontSize { get; set; }

    public TextEditorPageViewModel(
        ILogger<TextEditorPageViewModel> logger,
        IWindowManager windowManager,
        IFileStore fileStore,
        IGarbageCollectorRunner garbageCollectorRunner,
        IConnection connection,
        ISettingsManager settingsManager) : base(windowManager)
    {
        _logger = logger;

        TabIcon = IconValues.FileEdit;
        TabTitle = "Text Editor";

        var initialSettings = settingsManager.Get<TextEditorSettings>();
        Theme = initialSettings.ThemeName;
        FontSize = initialSettings.FontSize;

        _loadFileCommand = ReactiveCommand.CreateFromTask<TextEditorPageContext, LoadResult>(async context =>
        {
            var db = connection.Db;
            var (isValid, hash, size) = context.FileId.Match(
                f0: loadoutFileId => LoadoutFile.Load(db, loadoutFileId) is var file && file.IsValid() ? (true, file.Hash, file.Size) : default,
                f1: libraryFileId => LibraryFile.Load(db, libraryFileId) is var file && file.IsValid() ? (true, file.Hash, file.Size) : default
            );

            if (!isValid) return new LoadResult(context, hash, Contents: null, Language.TextEditorPage_FileRemoved);

            // The page observes the file it saves, and loads it again each time it's shown
            if (context == _loadedContext && hash == _loadedHash) return new LoadResult(context, hash, Contents: null);

            if (size > MaxFileSize) return new LoadResult(context, hash, Contents: null, string.Format(Language.TextEditorPage_FileTooLarge, MaxFileSize));

            try
            {
                using var bytes = new MemoryStream();
                await using (var stream = await fileStore.GetFileStream(hash))
                {
                    await stream.CopyToAsync(bytes);
                }

                return TextFileContents.TryDecode(bytes.ToArray(), out var contents)
                    ? new LoadResult(context, hash, contents)
                    : new LoadResult(context, hash, Contents: null, Language.TextEditorPage_NotUnicodeText);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Unable to read `{Path}` for the text editor", context.FilePath);
                return new LoadResult(context, hash, Contents: null, string.Format(Language.TextEditorPage_LoadFailed, e.Message));
            }
        });

        var canSaveObservable = this.WhenAnyValue(
            vm => vm.Document,
            vm => vm.IsModified,
            vm => vm.IsReadOnly,
            (document, isModified, isReadOnly) => document != EmptyDocument && isModified && !isReadOnly
        );

        SaveCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            Debug.Assert(Context is not null);

            var loadoutFileId = Context.FileId.AsT0;
            var version = Document.Version;
            var previousHash = _loadedHash;

            try
            {
                // hash and store the new contents
                var bytes = _loadedContents!.Encode(Document.Text);
                var hash = Hash.From(XxHash3.HashToUInt64(bytes));
                var size = Size.From((ulong)bytes.Length);

                // The new contents are stored before the record that uses them is saved
                await using var heldOffCleanup = await garbageCollectorRunner.HoldOffAsync();

                using (var streamFactory = new MemoryStreamFactory(Context.FilePath, new MemoryStream(bytes, writable: false)))
                {
                    if (!await fileStore.HaveFile(hash))
                        await fileStore.BackupFiles([new ArchivedFileEntry(streamFactory, hash, size)], deduplicate: false);
                }

                // Set before the commit, which makes the page look at the file again
                _loadedHash = hash;

                // update the file, unless it was removed in the meantime
                var isRemoved = false;
                using (var tx = connection.BeginTransaction())
                {
                    tx.Add(loadoutFileId.Value, (innerTx, basis, id) =>
                    {
                        isRemoved = !LoadoutFile.Load(basis, id).IsValid();
                        if (isRemoved) return;

                        innerTx.Add(id, LoadoutFile.Hash, hash);
                        innerTx.Add(id, LoadoutFile.Size, size);
                    });
                    // TODO: Revise
                    await tx.Commit();
                }

                if (isRemoved)
                {
                    _loadedHash = previousHash;
                    ErrorMessage = Language.TextEditorPage_FileRemoved;
                    return;
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Unable to save `{Path}` from the text editor", Context.FilePath);
                _loadedHash = previousHash;
                ErrorMessage = string.Format(Language.TextEditorPage_SaveFailed, e.Message);
                return;
            }

            ErrorMessage = string.Empty;

            // Text typed while saving still has to be saved
            if (Document.Version == version) IsModified = false;
        }, canSaveObservable);

        this.WhenActivated(disposables =>
        {
            this.WhenAnyValue(vm => vm.Context)
                .WhereNotNull()
                .Select(context =>
                {
                    var sliceDescriptor = context.FileId.Match(
                        f0: loadoutFileId => SliceDescriptor.Create(loadoutFileId),
                        f1: libraryFileId => SliceDescriptor.Create(libraryFileId)
                    );

                    return connection.ObserveDatoms(sliceDescriptor).Select(_ => context);
                })
                .Switch()
                .OffUi()
                .InvokeReactiveCommand(_loadFileCommand)
                .DisposeWith(disposables);

            this.WhenAnyObservable(vm => vm._loadFileCommand)
                .OnUI()
                .SubscribeWithErrorLogging(output =>
                {
                    var (context, hash, contents, errorMessage) = output;
                    var filePath = context.FilePath;
                    var fileName = filePath.FileName.ToString();
                    TabTitle = fileName;
                    ErrorMessage = errorMessage;

                    // Never replace unsaved edits
                    if (contents is null || (IsModified && context == _loadedContext)) return;

                    var document = new TextDocument(new StringTextSource(contents.Text))
                    {
                        FileName = fileName,
                    };

                    _loadedContext = context;
                    _loadedHash = hash;
                    _loadedContents = contents;
                    Document = document;
                    IsReadOnly = context.IsReadOnly || context.FileId.IsT1;
                })
                .DisposeWith(disposables);

            ObservableExtensions.AsSystemObservable(settingsManager.GetChanges<TextEditorSettings>(prependCurrent: false))
                .OnUI()
                .SubscribeWithErrorLogging(settings =>
                {
                    Theme = settings.ThemeName;
                    FontSize = settings.FontSize;
                })
                .DisposeWith(disposables);

            this.WhenAnyValue(vm => vm.Theme, vm => vm.FontSize)
                // NOTE(erri120): Sample to prevent rapid changes when using scroll wheel to change font size
                .Sample(interval: TimeSpan.FromMilliseconds(500))
                .SubscribeWithErrorLogging(_ =>
                {
                    settingsManager.Update<TextEditorSettings>(settings => settings with
                    {
                        ThemeName = Theme,
                        FontSize = FontSize,
                    });
                })
                .DisposeWith(disposables);
        });
    }

    private bool _isAskingToClose;

    /// <inheritdoc/>
    public override bool CanClose(Action closeAfterConfirmation)
    {
        if (!IsModified || IsReadOnly) return true;
        if (!_isAskingToClose) _ = AskToClose(closeAfterConfirmation);
        return false;
    }

    private async Task AskToClose(Action close)
    {
        _isAskingToClose = true;

        try
        {
            var discardButtonId = ButtonDefinitionId.From("Discard");
            var dialog = DialogFactory.CreateStandardDialog(
                title: Language.TextEditorPage_UnsavedChanges_Title,
                new StandardDialogParameters
                {
                    Text = string.Format(Language.TextEditorPage_UnsavedChanges_Description, TabTitle),
                },
                buttonDefinitions:
                [
                    DialogStandardButtons.Cancel,
                    new DialogButtonDefinition(Language.TextEditorPage_UnsavedChanges_Discard, discardButtonId, ButtonAction.None, ButtonStyling.Destructive),
                    new DialogButtonDefinition(Language.TextEditorPage_UnsavedChanges_Save, ButtonDefinitionId.Accept, ButtonAction.Accept, ButtonStyling.Primary),
                ]
            );

            var result = await WindowManager.ShowDialog(dialog, DialogWindowType.Modal);

            if (result.ButtonId == discardButtonId) IsModified = false;
            else if (result.ButtonId == ButtonDefinitionId.Accept) await SaveCommand.Execute();
            else return;

            // Still modified if saving failed
            if (!IsModified) close();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while closing the text editor");
        }
        finally
        {
            _isAskingToClose = false;
        }
    }
}
