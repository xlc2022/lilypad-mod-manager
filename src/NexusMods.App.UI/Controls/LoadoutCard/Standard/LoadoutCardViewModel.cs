using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DynamicData;
using DynamicData.Aggregation;
using Humanizer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using Avalonia.Platform.Storage;
using NexusMods.App.UI.Controls.LoadoutBadge;
using NexusMods.App.UI.Overlays.Generic.MessageBox.Ok;
using NexusMods.Collections.Portability;
using NexusMods.App.UI.Extensions;
using NexusMods.App.UI.Pages;
using NexusMods.App.UI.Pages.MyLoadouts;
using NexusMods.App.UI.Windows;
using NexusMods.App.UI.Dialog.Enums;
using NexusMods.UI.Sdk.Dialog.Enums;
using NexusMods.App.UI.Resources;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.UI.Sdk;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace NexusMods.App.UI.Controls.LoadoutCard;

public class LoadoutCardViewModel : AViewModel<ILoadoutCardViewModel>, ILoadoutCardViewModel
{
    private readonly ILogger<LoadoutCardViewModel> _logger;
    private readonly ILoadoutManager _loadoutManager;

    public LoadoutCardViewModel(Loadout.ReadOnly loadout, IConnection conn, IServiceProvider serviceProvider)
    {
        LoadoutVal = loadout;
        _logger = serviceProvider.GetRequiredService<ILogger<LoadoutCardViewModel>>();
        _loadoutManager = serviceProvider.GetRequiredService<ILoadoutManager>();
        LoadoutName = loadout.Name;
        var badgeVm = serviceProvider.GetRequiredService<ILoadoutBadgeViewModel>();
        badgeVm.LoadoutValue = loadout;
        LoadoutBadgeViewModel = badgeVm;
        
        DeleteLoadoutCommand = ReactiveCommand.CreateFromTask(() => RunIfGameIsFound(loadout, serviceProvider, () =>
            {
                IsDeleting = true;
                return DeleteLoadout(loadout);
            }
        ));
        
        CloneLoadoutCommand = ReactiveCommand.CreateFromTask(() => RunIfGameIsFound(loadout, serviceProvider, () =>
            {
                return CopyLoadout(loadout);
            }
        ));
        
        RenameLoadoutCommand = ReactiveCommand.CreateFromTask(() => RenameLoadout(loadout, serviceProvider));
        ExportLoadoutCommand = ReactiveCommand.CreateFromTask(() => RunIfGameIsFound(loadout, serviceProvider, () => ExportLoadout(loadout, serviceProvider)));
        CompareSetupCommand = ReactiveCommand.CreateFromTask(() => RunIfGameIsFound(loadout, serviceProvider, () => CompareSetup(loadout, serviceProvider)));

        this.WhenActivated(d =>
        {
            Observable.FromAsync(() => LoadImage(loadout.Game))
                .OnUI()
                .BindToVM(this, x => x.LoadoutImage)
                .DisposeWith(d);
            
            Loadout.Observe(conn, loadout.Id)
                .Select(l => l.Name)
                .OnUI()
                .BindToVM(this, x => x.LoadoutName)
                .DisposeWith(d);
            
            // Read from the database, because the game can be missing
            GameInstallMetadata.Observe(conn, loadout.InstallationId)
                .Select(metadata => GameInstallMetadata.LastSyncedLoadout.TryGetValue(metadata, out var appliedLoadoutId) && appliedLoadoutId == loadout.Id)
                .OnUI()
                .BindToVM(this, x => x.IsLoadoutApplied)
                .DisposeWith(d);

            var interval = Observable.Interval(TimeSpan.FromMinutes(1)).Prepend(0);
            
            interval.Select(_ => FormatCreatedTime(loadout.GetCreatedAt()))
                .OnUI()
                .BindToVM(this, x => x.HumanizedLoadoutCreationTime)
                .DisposeWith(d);

            interval.Select(_ =>
                    {
                        if (loadout.LastAppliedDateTime.TryGet(out var lastAppliedTime))
                        {
                            return FormatLastAppliedTime(lastAppliedTime);
                        }
                        return "";
                    }
                )
                .OnUI()
                .BindToVM(this, x => x.HumanizedLoadoutLastApplyTime)
                .DisposeWith(d);

            LoadoutDataProviderHelper
                .CountAllLoadoutItems(serviceProvider, loadout.LoadoutId)
                .Select(FormatNumMods)
                .OnUI()
                .BindToVM(this, x => x.LoadoutModCount)
                .DisposeWith(d);

            Loadout.ObserveAll(conn)
                .Filter(l => l.IsVisible() && l.Installation.Path == loadout.Installation.Path && l.LoadoutId != loadout.LoadoutId)
                .Count()
                .Select(count => count == 0)
                .OnUI()
                .BindToVM(this, x => x.IsLastLoadout)
                .DisposeWith(d);

        });
        
    }
    
    public Loadout.ReadOnly LoadoutVal { get; }
    public ILoadoutBadgeViewModel LoadoutBadgeViewModel { get; private set; }
    [Reactive] public string LoadoutName { get; private set; }
    [Reactive] public IImage? LoadoutImage { get; private set; } 
    [Reactive] public bool IsLoadoutApplied { get; private set; } = false;
    [Reactive] public string HumanizedLoadoutLastApplyTime { get; private set; } = "";
    [Reactive] public string HumanizedLoadoutCreationTime { get; private set; } = "";
    [Reactive] public string LoadoutModCount { get; private set; } = "";
    [Reactive] public bool IsDeleting { get;  private set; } = false;
    public bool IsSkeleton => false;
    public required ReactiveCommand<Unit, Unit> VisitLoadoutCommand { get; init; }
    public ReactiveCommand<Unit, Unit> CloneLoadoutCommand { get; } 
    public ReactiveCommand<Unit, Unit> DeleteLoadoutCommand { get; }
    public ReactiveCommand<Unit, Unit> RenameLoadoutCommand { get; }
    public ReactiveCommand<Unit, Unit> ExportLoadoutCommand { get; }
    public ReactiveCommand<Unit, Unit> CompareSetupCommand { get; }
    
    [Reactive] public bool IsLastLoadout { get; set; } = true;
    
    
    private static string FormatNumMods(int numMods)
    {
        return string.Format(Language.LoadoutCardViewModel_FormatNumMods_Mods__0_, numMods);
    }
    
    private static string FormatCreatedTime(DateTimeOffset creationTime)
    {
        return string.Format(Language.LoadoutCardViewModel_CreationTimeConverter_Created__0_, creationTime.Humanize());
    }
    
    private static string FormatLastAppliedTime(DateTimeOffset lastAppliedTime)
    {
        var stringTime = lastAppliedTime == DateTimeOffset.MinValue ? Language.HumanizedDateTime_Never : lastAppliedTime.Humanize();
        return string.Format(Language.LoadoutCardViewModel_FormatLastAppliedTime_Last_applied__0_, stringTime);
    }

    private async Task<Bitmap?> LoadImage(IGameData game)
    {
        return await Task.Run(async () =>
        {
            try
            {
                var stream = await game.IconImage.GetStreamAsync();
                return Bitmap.DecodeToWidth(stream, (int) ImageSizes.GameThumbnail.Width);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "While loading game image for {GameName}", game.DisplayName);
                return null;
            }
        });
    }
    
    /// <summary>
    /// Runs an operation that needs the game folder, or tells the user that the game can't be found.
    /// </summary>
    private static Task RunIfGameIsFound(Loadout.ReadOnly loadout, IServiceProvider serviceProvider, Func<Task> operation)
    {
        if (serviceProvider.GetRequiredService<IGameRegistry>().TryGetGameInstallation(loadout, out _)) return operation();

        return MessageBoxOkViewModel.Show(serviceProvider, Language.Loadout_GameNotFound_Title, string.Format(Language.Loadout_GameNotFound_Description, loadout.Game.DisplayName));
    }

    private Task DeleteLoadout(Loadout.ReadOnly loadout)
    {
        return Task.Run(() => _loadoutManager.DeleteLoadout(loadout));
    }

    private Task CopyLoadout(Loadout.ReadOnly loadout)
    {
        return Task.Run(() => _loadoutManager.CopyLoadout(loadout));
    }

    private async Task RenameLoadout(Loadout.ReadOnly loadout, IServiceProvider serviceProvider)
    {
        var windowManager = serviceProvider.GetRequiredService<IWindowManager>();
        var currentName = LoadoutName;
        var newName = await LoadoutNamePrompt.Ask(
            dialog => windowManager.ShowDialog(dialog, DialogWindowType.Modal),
            (text, error) => LoadoutNamePrompt.RenameDialog(currentName, text, error),
            currentName
        );
        if (newName is null) return;

        try
        {
            var renamed = await Task.Run(() => _loadoutManager.RenameLoadout(loadout.LoadoutId, newName).AsTask());
            LoadoutName = renamed.Name;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to rename loadout {Name}", currentName);
            await MessageBoxOkViewModel.Show(serviceProvider, Language.LoadoutRename_Title, e.Message);
        }
    }

    private async Task ExportLoadout(Loadout.ReadOnly loadout, IServiceProvider serviceProvider)
    {
        var avaloniaInterop = serviceProvider.GetRequiredService<IAvaloniaInterop>();
        var destination = await avaloniaInterop.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Language.LoadoutExport_PickerTitle,
            SuggestedFileName = SafeFileName(loadout.Name) + LoadoutPackage.Extension,
            DefaultExtension = LoadoutPackage.Extension.TrimStart('.'),
            ShowOverwritePrompt = true,
            FileTypeChoices =
            [
                new FilePickerFileType(Language.LoadoutPortability_FileTypeName) { Patterns = ["*" + LoadoutPackage.Extension] },
            ],
        });
        if (destination is null) return;

        try
        {
            var exporter = serviceProvider.GetRequiredService<LoadoutExporter>();
            var result = await Task.Run(() => exporter.Export(loadout.Rebase(), destination.Value));
            var description = string.Format(Language.LoadoutExport_DoneDescription, result.ModCount, result.Path.FileName, result.DownloadCount);
            if (result.Fingerprint is not null) description += Language.LoadoutExport_FingerprintNote;
            await MessageBoxOkViewModel.Show(serviceProvider, Language.LoadoutExport_DoneTitle, description);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to export loadout {Name}", loadout.Name);
            await MessageBoxOkViewModel.Show(serviceProvider, Language.LoadoutExport_FailedTitle, e.Message);
        }
    }

    private async Task CompareSetup(Loadout.ReadOnly loadout, IServiceProvider serviceProvider)
    {
        loadout = loadout.Rebase();
        if (!SetupFingerprintService.IsApplied(loadout))
        {
            await MessageBoxOkViewModel.Show(serviceProvider,
                Language.LoadoutCompare_NotAppliedTitle,
                string.Format(Language.LoadoutCompare_NotAppliedDescription, loadout.Name));
            return;
        }

        var avaloniaInterop = serviceProvider.GetRequiredService<IAvaloniaInterop>();
        var paths = await avaloniaInterop.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Language.LoadoutCompare_PickerTitle,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(Language.LoadoutPortability_FileTypeName) { Patterns = ["*" + LoadoutPackage.Extension] },
            ],
        });
        if (paths.Length == 0) return;

        try
        {
            var fingerprintService = serviceProvider.GetRequiredService<SetupFingerprintService>();
            var result = await Task.Run(() => fingerprintService.CompareWithPackage(loadout, paths[0]));
            var fileName = paths[0].FileName;

            if (result is null)
            {
                await MessageBoxOkViewModel.Show(serviceProvider,
                    Language.LoadoutCompare_NoFingerprintTitle,
                    string.Format(Language.LoadoutCompare_NoFingerprintDescription, fileName));
                return;
            }

            var comparison = result.Comparison;
            if (comparison.Same)
            {
                await MessageBoxOkViewModel.Show(serviceProvider,
                    Language.LoadoutCompare_SameTitle,
                    string.Format(Language.LoadoutCompare_SameDescription, fileName));
                return;
            }

            const int maxListed = 100;
            var lines = comparison.Missing.Select(f => $"- missing: `{f.Path}`")
                .Concat(comparison.Extra.Select(f => $"- extra: `{f.Path}`"))
                .Concat(comparison.Changed.Select(f => $"- changed: `{f.Path}`"))
                .ToList();
            var details = string.Join("\n", lines.Take(maxListed));
            if (lines.Count > maxListed) details += $"\n- … and {lines.Count - maxListed} more";

            await MessageBoxOkViewModel.Show(serviceProvider,
                Language.LoadoutCompare_DifferentTitle,
                string.Format(Language.LoadoutCompare_DifferentDescription, fileName, comparison.Missing.Count, comparison.Extra.Count, comparison.Changed.Count),
                details);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to compare loadout {Name} with {Path}", loadout.Name, paths[0]);
            await MessageBoxOkViewModel.Show(serviceProvider, Language.LoadoutCompare_FailedTitle, e.Message);
        }
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "loadout" : cleaned;
    }
}
