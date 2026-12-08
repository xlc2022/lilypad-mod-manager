namespace NexusMods.Networking.Steam.Exceptions;

/// <summary>
/// Steam answered a request with a refusal. Unlike a network error, asking again gets the same answer, so these are
/// never retried.
/// </summary>
public abstract class SteamRefusedException : Exception
{
    protected SteamRefusedException(string message) : base(message) { }
}
