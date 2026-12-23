namespace NexusMods.Collections;

/// <summary>
/// A mod that couldn't be downloaded or installed, and why.
/// </summary>
public record FailedMod(string Name, string Reason)
{
    /// <summary>
    /// Creates a value from the exception that made it fail.
    /// </summary>
    public static FailedMod Create(string name, Exception exception) => new(name, exception.GetBaseException().Message);
}
