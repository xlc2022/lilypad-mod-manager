using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.ProxyConsole.Tests;

public class LoggingRenderer : IRenderer
{
    private readonly List<(string Method, object Message)> _messages = [];

    // Messages arrive on other threads while a test looks at them
    public (string Method, object Message)[] Messages
    {
        get
        {
            lock (_messages) return _messages.ToArray();
        }
    }

    public ValueTask RenderAsync(IRenderable renderable)
    {
        lock (_messages) _messages.Add(("RenderAsync", renderable));
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearAsync()
    {
        lock (_messages) _messages.Add(("ClearAsync", ""));
        return ValueTask.CompletedTask;
    }
}
