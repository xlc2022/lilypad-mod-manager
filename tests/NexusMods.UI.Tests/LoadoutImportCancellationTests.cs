using FluentAssertions;
using NexusMods.App.UI.Pages.MyLoadouts.GameLoadoutsSectionEntry;
using Xunit;

namespace NexusMods.UI.Tests;

public class LoadoutImportCancellationTests
{
    [Fact]
    public async Task A_cancel_by_the_user_ends_the_import_quietly()
    {
        using var user = new CancellationTokenSource();

        var result = await GameLoadoutsSectionEntryViewModel.RunUnlessCancelledByUser<string>(async token =>
        {
            await user.CancelAsync();
            token.ThrowIfCancellationRequested();
            return "imported";
        }, user.Token);

        result.Should().BeNull();
    }

    [Fact]
    public async Task A_download_timeout_is_a_failure()
    {
        using var user = new CancellationTokenSource();

        // What HttpClient throws when a request times out.
        var act = () => GameLoadoutsSectionEntryViewModel.RunUnlessCancelledByUser<string>(
            _ => throw new TaskCanceledException("Timed out", new TimeoutException()), user.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
