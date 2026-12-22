using NexusMods.Sdk.ProxyConsole;
using Rendering = Spectre.Console.Rendering;

namespace NexusMods.ProxyConsole.RenderDefinitions;

/// <summary>
/// Base class for the messages that control the progress display. They have to be registered to be sent to the client,
/// where <see cref="SpectreRenderer"/> handles them itself; they are not something to draw.
/// </summary>
public abstract class AProgressRenderDefinition<T>(string id) : ARenderableDefinition<T>(id) where T : IRenderable
{
    /// <inheritdoc />
    protected override ValueTask<Rendering.IRenderable> ToSpectreAsync(T renderable, Func<IRenderable, ValueTask<Rendering.IRenderable>> subConvert)
        => throw new NotSupportedException($"{typeof(T).Name} can't be drawn");
}

/// <summary>
/// Definition of <see cref="StartProgress"/>.
/// </summary>
public class StartProgressRenderDefinition() : AProgressRenderDefinition<StartProgress>("975470D5-C116-45CD-8775-5865738CEB22");

/// <summary>
/// Definition of <see cref="StopProgress"/>.
/// </summary>
public class StopProgressRenderDefinition() : AProgressRenderDefinition<StopProgress>("CE07A69E-A2BE-4BC1-84F8-D3DA253A7497");

/// <summary>
/// Definition of <see cref="CreateProgressTask"/>.
/// </summary>
public class CreateProgressTaskRenderDefinition() : AProgressRenderDefinition<CreateProgressTask>("728D7277-C3D1-4EFA-B204-7C3593BAE8A4");

/// <summary>
/// Definition of <see cref="UpdateTask"/>.
/// </summary>
public class UpdateTaskRenderDefinition() : AProgressRenderDefinition<UpdateTask>("C82C7CDB-8753-4B13-8708-066AEFC36335");

/// <summary>
/// Definition of <see cref="DeleteProgressTask"/>.
/// </summary>
public class DeleteProgressTaskRenderDefinition() : AProgressRenderDefinition<DeleteProgressTask>("16CAD03D-4703-4B6B-84DE-C392F600B87E");
