using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Storage;

namespace NexusMods.MnemonicDB.InternalTxFunctions;

/// <summary>
/// Adds the declared attributes the database doesn't have yet, and turns their value index on or off to match the
/// declaration. The Rust database does the work (<c>migrate_attributes</c>).
/// </summary>
internal class SimpleMigration : AInternalFn
{
    private readonly IAttribute[] _declaredAttributes;

    public SimpleMigration(IAttribute[] attributes)
    {
        _declaredAttributes = attributes;
    }

    public override void Execute(DatomStore store) => store.Migrate(_declaredAttributes);
}
