using System.Runtime.InteropServices;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.DatomIterators;
using NexusMods.MnemonicDB.Abstractions.Internals;
using NexusMods.MnemonicDB.Storage;
using NexusMods.Native.Database;

namespace NexusMods.MnemonicDB.InternalTxFunctions;

/// <summary>
/// Rewrites or deletes stored datoms of every index in place, without a new transaction.
/// </summary>
internal class ScanUpdate : AInternalFn
{
    private readonly IConnection.ScanFunction _function;

    public ScanUpdate(IConnection.ScanFunction function)
    {
        _function = function;
    }

    public override void Execute(DatomStore store)
    {
        using var value = new PooledMemoryBufferWriter();
        store.ScanUpdate((datom, replacement) =>
        {
            var prefix = MemoryMarshal.Read<KeyPrefix>(datom);
            value.Reset();
            var type = _function(ref prefix, datom[KeyPrefix.Size..], value);
            switch (type)
            {
                case ScanResultType.Update:
                    var span = replacement.GetSpan(KeyPrefix.Size + value.Length);
                    MemoryMarshal.Write(span, prefix);
                    value.GetWrittenSpan().CopyTo(span[KeyPrefix.Size..]);
                    replacement.Advance(KeyPrefix.Size + value.Length);
                    return NativeScanAction.Replace;
                case ScanResultType.Delete:
                    return NativeScanAction.Delete;
                default:
                    return NativeScanAction.Keep;
            }
        });
    }
}
