using NexusMods.Abstractions.Steam.Values;

namespace NexusMods.Networking.Steam.Exceptions;

/// <summary>
/// Steam gave no decryption key for a depot, usually because the signed-in account doesn't own it.
/// </summary>
public class FailedToGetDepotKey : SteamRefusedException
{
    public FailedToGetDepotKey(AppId appId, DepotId depotId, string result)
        : base($"Steam didn't give the key of depot {depotId.Value} (app {appId.Value}): {result}.")
    {
        AppId = appId;
        DepotId = depotId;
    }

    public DepotId DepotId { get; }

    public AppId AppId { get; }
}
