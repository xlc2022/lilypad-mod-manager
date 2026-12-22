using NexusMods.Paths;
using NexusMods.Sdk.Jobs;

namespace NexusMods.Sdk.Tests;

public class StreamProgressWrapperTests
{
    [Test]
    public async Task ResumedDownloadStartsWithoutASpeed()
    {
        var reports = new List<(Size Written, double Speed)>();
        using var inner = new MemoryStream(new byte[1000]) { Position = 1000 };

        await using var stream = new StreamProgressWrapper<List<(Size, double)>>(inner, reports, static (list, report) => list.Add(report), timeProvider: new ImmediateTimeProvider());

        await Assert.That(reports.Single()).IsEqualTo((Size.From(1000), 0d));
    }

    /// <summary>
    /// The first tick comes as early as it can: before the timer is returned.
    /// </summary>
    private sealed class ImmediateTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }
}
