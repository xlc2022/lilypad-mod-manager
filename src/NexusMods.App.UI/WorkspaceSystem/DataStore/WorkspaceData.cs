using JetBrains.Annotations;

namespace NexusMods.App.UI.WorkspaceSystem;

[PublicAPI]
public sealed record WorkspaceData
{
    public required WorkspaceId Id { get; init; }

    public required IWorkspaceContext Context { get; init; }

    public required PanelData[] Panels { get; init; }

    /// <summary>
    /// Whether the panels were arranged for a workspace that is wider than tall.
    /// </summary>
    public bool IsHorizontal { get; init; }

    /// <summary>
    /// Position of the selected panel in <see cref="Panels"/>.
    /// </summary>
    public int SelectedPanelIndex { get; init; }
}
