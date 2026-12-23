using NexusMods.Jobs.Tests;
using NexusMods.Jobs.Tests.TestInfrastructure;
using NexusMods.Sdk.Jobs;

namespace NexusMods.Backend.Tests.Jobs.Unit;

public class HasActiveJobTests : AJobsTest
{
    [Test]
    public async Task Should_Emit_False_When_No_Job_Ever_Ran()
    {
        var values = new List<bool>();

        using var subscription = JobMonitor.HasActiveJob<SimpleTestJob>(static _ => true).Subscribe(values.Add);

        await Assert.That(values).IsEquivalentTo([false]);
    }
}
