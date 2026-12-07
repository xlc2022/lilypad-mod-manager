using System.Threading;

namespace NexusMods.HyperDuck;

/// <summary>
/// The revision of a table function's data: live queries that read the function run again when it changes. A table
/// function registered outside this library (by native code) is known to live queries through one of these, given
/// to <see cref="DuckDB.RegisterRevision"/>.
/// </summary>
public class TableRevision
{
    private ulong _revision;

    /// <summary>
    /// The function's name, upper case, as query plans name it.
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// Changes whenever the function's data may have changed.
    /// </summary>
    public ulong Revision => _revision;

    /// <summary>
    /// Marks the function's data as changed.
    /// </summary>
    public void Revise()
    {
        Interlocked.Increment(ref _revision);
    }
}
