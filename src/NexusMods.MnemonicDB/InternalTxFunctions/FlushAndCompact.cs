using NexusMods.MnemonicDB.Storage;

namespace NexusMods.MnemonicDB.InternalTxFunctions;

/// <summary>
/// Kept for callers of <c>FlushAndCompact</c>: every commit of the Rust database is already on disk, and the file
/// is compacted when the database closes (compacting needs every reader gone). Changes nothing.
/// </summary>
internal class FlushAndCompact(bool verify) : AInternalFn
{
    // ReSharper disable once UnusedMember.Local
    private readonly bool _verify = verify;

    public override void Execute(DatomStore store)
    {
    }
}
