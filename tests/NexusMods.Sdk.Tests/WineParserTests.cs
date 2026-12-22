namespace NexusMods.Sdk.Tests;

public class WineParserTests
{
    [Test]
    [Arguments("WINEDLLOVERRIDES=\"winmm,version=n,b\" %command%")]
    [Arguments("WINEDLLOVERRIDES='winmm,version=n,b' %command%")]
    [Arguments("WINEDLLOVERRIDES=winmm,version=n,b %command%")]
    [Arguments("WINEDLLOVERRIDES=\"winmm,version=native,builtin\" %command%")]
    [Arguments("WINEDLLOVERRIDES=\"winmm,version=N,Builtin\" %command%")]
    public async Task EverySpellingThatWineAcceptsIsRead(string launchOptions)
    {
        var overrides = WineParser.ParseEnvironmentVariable(WineParser.GetWineDllOverridesSection(launchOptions));

        await Assert.That(overrides.Select(x => x.DllName)).IsEquivalentTo(["winmm", "version"]);
        foreach (var dllOverride in overrides)
        {
            await Assert.That(dllOverride.OverrideTypes.SequenceEqual([WineDllOverrideType.Native, WineDllOverrideType.BuiltIn])).IsTrue();
        }
    }
}
