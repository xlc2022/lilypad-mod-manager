using System.Diagnostics;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using NexusMods.ProxyConsole;
using NexusMods.Sdk.ProxyConsole;
using NexusMods.Sdk.Settings;
using NexusMods.SingleProcess;
using NexusMods.SingleProcess.Exceptions;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;

namespace NexusMods.CLI.Tests;

/// <summary>
/// The file that says which process is the main one, and the commands that other processes send to it.
/// </summary>
public sealed class SingleProcessTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly TemporaryPath _folder;
    private readonly ISettingsManager _settings = Substitute.For<ISettingsManager>();
    private readonly CommandState _state = new();
    private readonly ServiceProvider _services;

    public SingleProcessTests(TemporaryFileManager temporaryFileManager)
    {
        _folder = temporaryFileManager.CreateFolder();
        _settings.Get<CliSettings>().Returns(new CliSettings { SyncFile = SyncFilePath });

        _services = new ServiceCollection()
            .AddLogging()
            .AddDefaultRenderers()
            .AddDefaultParsers()
            .AddSingleton<CommandLineConfigurator>()
            .AddSingleton(_state)
            .AddSingleton(_settings)
            .AddSingleton<SyncFile>()
            .AddSingleton<CliServer>()
            .AddTransient<CliClient>()
            .AddVerb(typeof(SingleProcessTests).GetMethod(nameof(Exit))!)
            .AddVerb(typeof(SingleProcessTests).GetMethod(nameof(WaitUntilCancelled))!)
            .BuildServiceProvider();
    }

    // The folder doesn't exist yet
    private AbsolutePath SyncFilePath => _folder.Path / "missing" / "test.sync";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _services.GetRequiredService<CliServer>().StopAsync(CancellationToken.None);
        await _services.DisposeAsync();
        await _folder.DisposeAsync();
    }

    private SyncFile OpenSyncFile() => new(NullLogger<SyncFile>.Instance, _settings);

    /// <summary>
    /// Writes the raw values of the file: the process id and port, and the start time.
    /// </summary>
    private void WriteSyncFile(int processId, int port, ulong? startTime = null)
    {
        using var array = new MultiProcessSharedArray(SyncFilePath, itemCount: 8);
        array.CompareAndSwap(0, array.Get(0), ((ulong)processId << 32) | (uint)port).Should().BeTrue();
        if (startTime is not null) array.CompareAndSwap(1, array.Get(1), startTime.Value).Should().BeTrue();
    }

    [Fact]
    public void TheMainProcessIsFoundUntilItClearsTheFile()
    {
        using var main = OpenSyncFile();
        main.TrySetMain(port: 0).Should().BeTrue();

        using var other = OpenSyncFile();
        other.GetSyncInfo().Process!.Id.Should().Be(Environment.ProcessId);
        other.IsMainRunning.Should().BeFalse("it doesn't accept commands yet");

        main.TrySetMain(port: 1234).Should().BeTrue();
        other.GetSyncInfo().Port.Should().Be(1234);
        other.IsMainRunning.Should().BeTrue();

        main.ClearMain();
        other.GetSyncInfo().Process.Should().BeNull();
    }

    [Fact]
    public void AnotherProcessWithTheSameIdIsNotTheMainProcess()
    {
        using var unrelated = Process.Start(OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 60 127.0.0.1") { CreateNoWindow = true }
            : new ProcessStartInfo("sleep", "60"))!;
        try
        {
            // A file from an earlier run, whose process id was given to another program since
            using (var earlier = OpenSyncFile())
                earlier.TrySetMain(port: 1234).Should().BeTrue();
            WriteSyncFile(unrelated.Id, port: 1234);

            using var syncFile = OpenSyncFile();
            syncFile.GetSyncInfo().Process.Should().BeNull();
            syncFile.TrySetMain(port: 5678).Should().BeTrue();
        }
        finally
        {
            unrelated.Kill();
        }
    }

    [Fact]
    public void AFileThatStaysLockedIsAnError()
    {
        using var syncFile = OpenSyncFile();
        using var locked = File.Open(SyncFilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var sw = Stopwatch.StartNew();
        syncFile.Invoking(file => file.TrySetMain(port: 1234)).Should().Throw<IOException>();
        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(4), "another process may only need it for a moment");
    }

    [Fact]
    public async Task ACommandWithoutAMainProcessIsAnError()
    {
        await _services.GetRequiredService<CliClient>()
            .Invoking(client => client.ExecuteCommand(["exit"]))
            .Should().ThrowAsync<NoMainProcessStarted>();
    }

    [Theory]
    [InlineData("exit --code 0", 0, "Done")]
    [InlineData("exit --code 23", 23, "Done")]
    [InlineData("exit --code abc", 1, "Invalid integer `abc`")]
    [InlineData("exit --code -1", -1, "Expected failure")]
    [InlineData("exit --unparsed x", 1, "An error occurred")]
    [InlineData("nosuch", 1, "nosuch")]
    public async Task TheClientGetsTheExitCodeAndTheErrors(string args, int expectedExitCode, string expectedOutput)
    {
        await _services.GetRequiredService<CliServer>().StartCliServerAsync();

        var console = new TestConsole();
        var exitCode = await _services.GetRequiredService<CliClient>().ExecuteCommand(args.Split(' '), console).WaitAsync(Timeout);

        exitCode.Should().Be(expectedExitCode);
        console.Output.Should().Contain(expectedOutput);
    }

    [Fact]
    public async Task ACommandIsCancelledWhenItsClientIsGone()
    {
        await _services.GetRequiredService<CliServer>().StartCliServerAsync();

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", _services.GetRequiredService<SyncFile>().GetSyncInfo().Port);
        var adaptor = new ClientRendererAdaptor(client.GetStream(), new LoggingRenderer(), _services, ["wait"]);
        await _state.Started.Task.WaitAsync(Timeout);

        client.Close();
        await _state.Cancelled.Task.WaitAsync(Timeout);
        await adaptor.Invoking(x => x.RunningTask).Should().ThrowAsync<Exception>("it never got an exit code");
    }

    [Verb("exit", "Exits with a code")]
    public static async Task<int> Exit(
        [Option("c", "code", "The exit code", true)] int code,
        [Option("u", "unparsed", "An option of a type without a parser", true)] CommandState? unparsed,
        [Injected] IRenderer renderer)
    {
        if (code < 0) throw new InvalidOperationException("Expected failure");
        await renderer.RenderAsync(new Sdk.ProxyConsole.Text { Template = "Done" });
        return code;
    }

    [Verb("wait", "Waits until it is cancelled")]
    public static async Task<int> WaitUntilCancelled([Injected] CommandState state, [Injected] CancellationToken token)
    {
        state.Started.SetResult();
        try
        {
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        }
        finally
        {
            state.Cancelled.SetResult();
        }

        return 0;
    }

    public class CommandState
    {
        public TaskCompletionSource Started { get; } = new();
        public TaskCompletionSource Cancelled { get; } = new();
    }
}
