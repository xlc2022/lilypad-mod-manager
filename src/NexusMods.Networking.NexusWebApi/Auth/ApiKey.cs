using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.Attributes;
using NexusMods.MnemonicDB.Abstractions.Models;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// API Key storage for older Nexus Mods API calls. No model here because the
/// datamodel is so simple it's not worth it.
/// </summary>
public partial class ApiKey : IModelDefinition
{
    private const string Namespace = "NexusMods.Networking.NexusWebApi.Auth.ApiKey";
    
    /// <summary>
    /// API Key storage for older Nexus Mods API calls
    /// </summary>
    public static readonly StringAttribute Key = new(Namespace, nameof(Key));

    /// <summary>
    /// Simple gett
    /// </summary>
    public static string? Get(IDb db)
    {
        var id = All(db).FirstOrDefault();
        return !id.IsValid() ? null : id.Key;
    }
}
