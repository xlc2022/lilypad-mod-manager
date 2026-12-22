using FluentAssertions;
using NexusMods.Sdk.ProxyConsole;
using Table = NexusMods.Sdk.ProxyConsole.Table;

namespace NexusMods.ProxyConsole.Tests;

public class ProxyTests(IServiceProvider provider) : AProxyConsoleTest(provider)
{
    [Fact]
    public async Task CanRenderTest()
    {
        await Server.RenderAsync(new Text {Template = "Hello World!"});
        await Task.Delay(100);

        LoggingRenderer.Messages.Should().BeEquivalentTo(new List<(string Method, object Message)>
        {
            ("RenderAsync", new Text {Template = "Hello World!"})
        });
    }

    [Fact]
    public async Task CanRenderMultipleTexts()
    {
        await Server.RenderAsync(new Text {Template = "Hello World!1"});
        await Server.RenderAsync(new Text {Template = "Hello World!2"});
        await Server.RenderAsync(new Text {Template = "Hello World!3"});
        await Task.Delay(100);


        LoggingRenderer.Messages.Should().BeEquivalentTo(new List<(string Method, object Message)>
        {
            ("RenderAsync", new Text {Template = "Hello World!1"}),
            ("RenderAsync", new Text {Template = "Hello World!2"}),
            ("RenderAsync", new Text {Template = "Hello World!3"})
        });
    }

    [Fact]
    public async Task CanRenderTable()
    {
        await Server.RenderAsync(new Table
        {
            Columns =
            [
                new Text {Template = "Text"},
                new Text {Template = "Number"},
            ],
            Rows =
            [
                new IRenderable[] { new Text { Template = "Hello World!1" } , new Text { Template = "4" }},
                new IRenderable[] { new Text { Template = "Hello World!2" } , new Text { Template = "5" }},
            ]
        });

        await Task.Delay(100);

        LoggingRenderer.Messages.Should().BeEquivalentTo(new List<(string Method, object Message)>
        {
            ("RenderAsync",
                new Table
                {
                    Columns =
                    [
                        new Text {Template = "Text"},
                        new Text {Template = "Number"},
                    ],
                    Rows =
                    [
                        new IRenderable[] { new Text { Template = "Hello World!1" }, new Text { Template = "4" }},
                        new IRenderable[] { new Text { Template = "Hello World!2" }, new Text { Template = "5" }},
                    ],
                }),
        });
    }

    [Fact]
    public async Task CanRenderProgress()
    {
        var taskId = Guid.NewGuid();
        IRenderable[] messages =
        [
            new StartProgress(),
            new CreateProgressTask { TaskId = taskId, Text = "Working" },
            new UpdateTask { TaskId = taskId, IncrementProgressBy = 0.5 },
            new DeleteProgressTask { TaskId = taskId },
            new StopProgress(),
        ];
        foreach (var message in messages) await Server.RenderAsync(message);

        await Eventually(() => LoggingRenderer.Messages.Should().HaveCount(messages.Length));
        LoggingRenderer.Messages.Select(m => m.Message.GetType()).Should().Equal(messages.Select(m => m.GetType()));
        LoggingRenderer.Messages[2].Message.Should().BeEquivalentTo((UpdateTask)messages[2]);
    }

    [Fact]
    public async Task CanRenderFromSeveralThreads()
    {
        const int count = 500;
        await Parallel.ForAsync(0, count, async (i, _) => await Server.RenderAsync(new Text { Template = new string('x', i) }));

        await Eventually(() => LoggingRenderer.Messages.Should().HaveCount(count));
        LoggingRenderer.Messages.Select(m => ((Text)m.Message).Template.Length).Should().BeEquivalentTo(Enumerable.Range(0, count));
    }

    [Fact]
    public async Task TheClientEndsWithTheExitCode()
    {
        await Server.SendExitCodeAsync(23);
        (await Client.RunningTask.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(23);
    }
}
