using NexusMods.Abstractions.Steam.Values;

namespace NexusMods.Networking.Steam.Exceptions;

/// <summary>
/// Steam gave no request code for a manifest, so the manifest can't be downloaded.
/// </summary>
public class FailedToGetRequestCode : SteamRefusedException
{
    public FailedToGetRequestCode(AppId appId, DepotId depotId, ManifestId manifestId, string branch)
        : base($"Steam didn't allow downloading manifest {manifestId.Value} of depot {depotId.Value} (app {appId.Value}, branch {branch}).")
    {
        AppId = appId;
        DepotId = depotId;
        ManifestId = manifestId;
        Branch = branch;
    }

    public ManifestId ManifestId { get; }

    public DepotId DepotId { get; }

    public AppId AppId { get; }

    public string Branch { get; }
}
