using System.IO.Hashing;
using System.Text;
using FluentAssertions;

namespace NexusMods.Native.Tests;

public class LilypadCoreTests
{
    [Fact]
    public void LibraryLoadsAndReportsItsVersion()
    {
        LilypadCore.Version.Should().MatchRegex(@"^\d+\.\d+\.\d+");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(240)]
    [InlineData(241)]
    [InlineData(1024)]
    [InlineData(1_000_003)]
    public void XxHash3MatchesDotNet(int length)
    {
        // The app stores xxHash3 values computed by System.IO.Hashing; the native hasher must give the same value
        // for every input size (the algorithm has separate code paths for short, medium and long inputs).
        var data = new byte[length];
        new Random(length).NextBytes(data);

        LilypadCore.XxHash3(data).Should().Be(XxHash3.HashToUInt64(data));
    }

    [Theory]
    [InlineData("pe_product_version_250.bin", "2.5")]
    [InlineData("pe_product_version_251.bin", "2.51")]
    public void CyberpunkVersionReadsThePatchFromTheExecutable(string fixture, string expected)
    {
        var path = Path.Combine(AppContext.BaseDirectory, fixture);
        LilypadCore.ReadCyberpunkVersion(path).Should().Be(expected);
    }

    [Fact]
    public void BadRequestBecomesAnException()
    {
        var act = () => LilypadCore.FingerprintScan(Encoding.UTF8.GetBytes("{not json"), null, CancellationToken.None);
        act.Should().Throw<NativeCallException>().WithMessage("bad request*");
    }

    [Fact]
    public void CancelledTokenStopsBeforeCalling()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var act = () => LilypadCore.FingerprintScan("{}"u8, null, cts.Token);
        act.Should().Throw<OperationCanceledException>();
    }
}
