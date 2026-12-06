using JetBrains.Annotations;

namespace NexusMods.Native;

/// <summary>
/// A call into the native library failed.
/// </summary>
[PublicAPI]
public class NativeCallException : Exception
{
    /// <summary>
    /// Constructor.
    /// </summary>
    public NativeCallException(string message) : base(message) { }
}
