using Microsoft.Extensions.DependencyInjection;
using NexusMods.CLI.Types;
using NexusMods.Sdk.ProxyConsole;
using NexusMods.SingleProcess;

namespace NexusMods.CLI.Tests.VerbTests;

public class CommandLineConfiguratorTests
{
    [Theory]
    [InlineData("-p", "-e", "true", true)]
    [InlineData("--path", "--embed-all", "false", false)]
    [InlineData("--path", null, null, false)]
    public async Task NestedVerbBindsAliasesOptionalValuesAndInvocationServices(string pathOption, string? flagOption, string? flagValue, bool expectedFlag)
    {
        using var services = MakeServices();
        using var source = new CancellationTokenSource();
        var renderer = new LoggingRenderer();
        var state = services.GetRequiredService<InvocationState>();
        string[] args = ["tools", "test", "echo", pathOption, "path with spaces"];
        if (flagOption is not null) args = [..args, flagOption, flagValue!];

        var exitCode = await services.GetRequiredService<CommandLineConfigurator>().RunAsync(args, renderer, source.Token);

        Assert.Equal(23, exitCode);
        Assert.Equal(("path with spaces", expectedFlag, renderer, source.Token), state.Result);
    }

    [Theory]
    [InlineData("--help", 0, "--embed-all")]
    [InlineData("-h", 0, "--path")]
    [InlineData("", 1, "--path")]
    [InlineData("--path file --embed-all:bogus", 1, "bogus")]
    [InlineData("--path invalid-path", 1, "Invalid path")]
    [InlineData("--path file --embed-all", 1, "--embed-all")]
    [InlineData("--path file --unknown", 1, "--unknown")]
    [InlineData("-p first --path second", 1, "--path")]
    public async Task HelpAndInvalidInputRenderWithoutInvokingTheVerb(string options, int expectedExit, string expectedOutput)
    {
        using var services = MakeServices();
        var renderer = new LoggingRenderer();
        string[] args = ["tools", "test", "echo", ..options.Split(' ', StringSplitOptions.RemoveEmptyEntries)];

        var exitCode = await services.GetRequiredService<CommandLineConfigurator>().RunAsync(args, renderer, CancellationToken.None);

        Assert.Equal(expectedExit, exitCode);
        Assert.Contains(expectedOutput, RenderedText(renderer));
        Assert.Null(services.GetRequiredService<InvocationState>().Result);
    }

    [Fact]
    public async Task VersionOptionIsNotAddedByTheNewParser()
    {
        using var services = MakeServices();
        var renderer = new LoggingRenderer();

        var exitCode = await services.GetRequiredService<CommandLineConfigurator>().RunAsync(["--version"], renderer, CancellationToken.None);

        Assert.Equal(1, exitCode);
        Assert.Contains("--version", RenderedText(renderer));
    }

    [Fact]
    public async Task VerbExceptionsUseTheErrorRendererAndKeepTheFailureCode()
    {
        using var services = MakeServices();
        var renderer = new LoggingRenderer();

        var exitCode = await services.GetRequiredService<CommandLineConfigurator>().RunAsync(["fail"], renderer, CancellationToken.None);

        Assert.Equal(-1, exitCode);
        Assert.NotEmpty(renderer.Logs);
    }

    [Theory]
    [InlineData("FIRST://example/path", 0, true)]
    [InlineData("unsupported://example/path", 1, false)]
    public async Task AStandaloneProtocolUrlUsesOnlyTheMatchingHandler(string url, int expectedExit, bool handled)
    {
        var first = new ProtocolHandler("first");
        var second = new ProtocolHandler("second");
        using var services = MakeServices(first, second);
        using var source = new CancellationTokenSource();
        var renderer = new LoggingRenderer();

        var exitCode = await services.GetRequiredService<CommandLineConfigurator>().RunAsync([url], renderer, source.Token);

        Assert.Equal(expectedExit, exitCode);
        Assert.Equal(handled ? (new Uri(url).ToString(), source.Token) : ((string, CancellationToken)?)null, first.Received);
        Assert.Null(second.Received);
    }

    [Fact]
    public async Task AFailingProtocolHandlerIsAnError()
    {
        using var services = MakeServices(new ProtocolHandler("first") { Error = new InvalidOperationException("Expected failure") });
        var renderer = new LoggingRenderer();

        var exitCode = await services.GetRequiredService<CommandLineConfigurator>().RunAsync(["first://example/path"], renderer, CancellationToken.None);

        Assert.Equal(1, exitCode);
        Assert.Contains("Expected failure", RenderedText(renderer));
    }

    private static ServiceProvider MakeServices(params IIpcProtocolHandler[] handlers)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<CommandLineConfigurator>()
            .AddSingleton(new InvocationState())
            .AddDefaultParsers()
            .AddOptionParser<string>(value => (value, value == "invalid-path" ? "Invalid path" : null))
            .AddModule("tools", "Tools")
            .AddModule("tools test", "Test tools")
            .AddVerb(typeof(CommandLineConfiguratorTests).GetMethod(nameof(Echo))!)
            .AddVerb(typeof(CommandLineConfiguratorTests).GetMethod(nameof(Fail))!);
        foreach (var handler in handlers) services.AddSingleton(handler);
        return services.BuildServiceProvider();
    }

    private static string RenderedText(LoggingRenderer renderer) =>
        string.Concat(renderer.Logs.OfType<Text>().Select(text => string.Format(text.Template, text.Arguments)));

    [Verb("tools test echo", "Echo input")]
    public static Task<int> Echo(
        [Option("p", "path", "Path to echo")] string path,
        [Option("e", "embed-all", "Embed all files", true)] bool embedAll,
        [Injected] InvocationState state,
        [Injected] IRenderer renderer,
        [Injected] CancellationToken token)
    {
        state.Result = (path, embedAll, renderer, token);
        return Task.FromResult(23);
    }

    [Verb("fail", "Fail during invocation")]
    public static Task<int> Fail() => throw new InvalidOperationException("Expected failure");

    public class InvocationState
    {
        public (string Path, bool EmbedAll, IRenderer Renderer, CancellationToken Token)? Result { get; set; }
    }

    private sealed class ProtocolHandler(string protocol) : IIpcProtocolHandler
    {
        public string Protocol => protocol;
        public (string Url, CancellationToken Token)? Received { get; private set; }
        public Exception? Error { get; init; }

        public Task Handle(string url, CancellationToken cancellationToken)
        {
            Received = (url, cancellationToken);
            return Error is null ? Task.CompletedTask : Task.FromException(Error);
        }
    }
}
