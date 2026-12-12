using System.Collections.Concurrent;
using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DynamicData;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.App.UI;
using NexusMods.App.UI.LeftMenu.Items;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Loadouts;
using R3;
using Xunit;

namespace NexusMods.UI.Tests.Controls;

public class ApplyControlProgressTests(IServiceProvider provider) : AUiTest(provider)
{
    /// <summary>
    /// Replicates the exact reactive wiring of ApplyControlViewModel (visibility chain and
    /// status text chain) against the real JobMonitor, and asserts that a running
    /// SynchronizeLoadoutJob pulses the bar visible and streams SetStatus text through.
    /// </summary>
    [Fact]
    public async Task Apply_Progress_Chains_Report_Visibility_And_Status_Text()
    {
        var monitor = provider.GetRequiredService<IJobMonitor>();
        var loadoutId = LoadoutId.From(EntityId.From(0x9999));

        var isApplyingEmissions = new ConcurrentQueue<bool>();
        var textEmissions = new ConcurrentQueue<string>();

        // exact ApplyControlViewModel wiring
        using var visibilitySub = monitor.HasActiveJob<SynchronizeLoadoutJob>(job => job.LoadoutId == loadoutId)
            .Prepend(monitor.Jobs.Any(job => job.Definition is SynchronizeLoadoutJob sJob && sJob.LoadoutId == loadoutId))
            .OnUI()
            .Subscribe(isApplyingEmissions.Enqueue);

        using var textSub = monitor.ObserveActiveJobs<SynchronizeLoadoutJob>()
            .Prepend(ChangeSet<IJob, JobId>.Empty)
            .QueryWhenChanged(jobs =>
                {
                    if (jobs.Items.FirstOrDefault()?.Definition is SynchronizeLoadoutJob sJob && sJob.LoadoutId == loadoutId)
                        return sJob.StatusMessage.AsSystemObservable();
                    return new BindableReactiveProperty<string>(value: "").AsSystemObservable();
                }
            ).Switch()
            .OnUI()
            .Subscribe(textEmissions.Enqueue);

        var task = monitor.Begin(new SynchronizeLoadoutJob(loadoutId), async ctx =>
        {
            ctx.Definition.SetStatus("Collecting files");
            await Task.Delay(300, ctx.CancellationToken);
            ctx.Definition.SetStatus("(1/2) Extracting files");
            await Task.Delay(300, ctx.CancellationToken);
            return R3.Unit.Default;
        });

        await task.Job.WaitAsync();

        await Eventually(() =>
        {
            isApplyingEmissions.Should().Contain(true, "the visibility chain should pulse true while the job runs");
            isApplyingEmissions.Last().Should().BeFalse("the visibility chain should return to false once the job completes");
            textEmissions.Should().Contain("Collecting files", "SetStatus text should stream through the status chain");
            textEmissions.Should().Contain("(1/2) Extracting files", "later SetStatus text should stream through the status chain");
        });
    }

    /// <summary>
    /// Activates the real ApplyControlView with its design view model in a real window and
    /// asserts that, while applying, the progress bar is visible and actually renders the
    /// bound progress text (the ProgressBar template's text block).
    /// </summary>
    [Fact]
    public async Task Apply_Bar_Shows_Progress_Text_While_Applying()
    {
        await using var host = await App.GetControl<ApplyControlView, ApplyControlDesignViewModel, IApplyControlViewModel>();

        var (barVisible, formatValue, renderedText) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = host.ViewModel;
            using var _ = vm.ApplyCommand.Execute().Subscribe();

            var pb = host.View.FindControl<ProgressBar>("ProgressBarControl")!;

            // walk the visual tree for the template's progress text block
            var textBlock = pb.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(tb => tb.IsVisible);

            return (pb.IsVisible, pb.ProgressTextFormat, textBlock?.Text);
        });

        barVisible.Should().BeTrue("IsApplying = true should make the apply progress bar visible");
        formatValue.Should().Be("PROCESSING TEXT", "the ProcessingText -> ProgressTextFormat binding should have applied");
        renderedText.Should().Be("PROCESSING TEXT", "the ProgressBar template should render the progress text");
    }
}
