using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.App;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.NexusModsApi;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.CLI.Tests.VerbTests;

public class OptionParserTests(IServiceProvider provider)
{
    /// <summary>
    /// An option of a type without a parser can't be used.
    /// </summary>
    [Fact]
    public async Task EveryVerbOptionHasAParser()
    {
        await using var services = new ServiceCollection()
            .AddApp(startupMode: new StartupMode { RunAsMain = true, ShowUI = false })
            .BuildServiceProvider();
        var isService = services.GetRequiredService<IServiceProviderIsService>();

        var missing = services.GetServices<VerbDefinition>()
            .SelectMany(verb => verb.Options.Where(option => !option.IsInjected).Select(option => (verb.Name, option.LongName, option.Type)))
            .Where(option => !isService.IsService(typeof(IOptionParser<>).MakeGenericType(option.Type)));
        missing.Should().BeEmpty();
    }

    [Fact]
    public void ModAndFileIdsAreParsed()
    {
        Parse<ModId>("107").Should().Be((ModId.From(107), true));
        Parse<FileId>("123").Should().Be((FileId.From(123), true));

        Error<ModId>("abc").Should().Contain("abc");
        Error<FileId>("-1").Should().Contain("-1");
    }

    [Fact]
    public void UnknownNamesAreErrors()
    {
        Error<Loadout.ReadOnly>("nosuch").Should().Contain("nosuch");
        Error<Loadout.ReadOnly>("LoadoutId:not-hexadecimal").Should().Contain("not-hexadecimal");
        Error<ITool>("nosuch").Should().Contain("nosuch");
    }

    [Fact]
    public void AWrongIntegerIsNamedInTheError()
    {
        using var services = new ServiceCollection().AddDefaultParsers().BuildServiceProvider();
        services.GetRequiredService<IOptionParser<int>>().TryParse("abc", out _, out var error).Should().BeFalse();
        error.Should().Contain("abc");
    }

    private (T Value, bool Success) Parse<T>(string text) where T : notnull
    {
        var success = provider.GetRequiredService<IOptionParser<T>>().TryParse(text, out var value, out _);
        return (value, success);
    }

    private string Error<T>(string text) where T : notnull
    {
        provider.GetRequiredService<IOptionParser<T>>().TryParse(text, out _, out var error).Should().BeFalse();
        return error;
    }
}
