using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Storage;

namespace NexusMods.MnemonicDB.InternalTxFunctions;

/// <summary>
/// Deletes the entities and all associated datoms from the database including
/// the datoms in the history and tx log index.
/// </summary>
internal class Excise(EntityId[] ids) : AInternalFn
{
    public override void Execute(DatomStore store) => store.Excise(ids);
}
