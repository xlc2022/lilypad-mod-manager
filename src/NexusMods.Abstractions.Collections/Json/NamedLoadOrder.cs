using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace NexusMods.Abstractions.Collections.Json;

/// <summary>
/// One of a game's named load orders, as a collection made with Vortex carries it in <c>fbLoadOrders</c>
/// (for example Cyberpunk 2077's archive load order, <c>cyberpunk2077-archive</c>).
/// </summary>
[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public class NamedLoadOrder
{
    /// <summary>
    /// The load order's id, chosen by the game's Vortex extension.
    /// </summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary>
    /// The entries, first to load first.
    /// </summary>
    [JsonPropertyName("entries")]
    public LoadOrderEntry[] Entries { get; init; } = [];
}

/// <summary>
/// An entry of a Vortex load order.
/// </summary>
[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public class LoadOrderEntry
{
    /// <summary>
    /// What the game's Vortex extension orders, such as an archive file name.
    /// </summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary>
    /// Display name.
    /// </summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>
    /// Whether the entry is enabled.
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; init; } = true;
}
