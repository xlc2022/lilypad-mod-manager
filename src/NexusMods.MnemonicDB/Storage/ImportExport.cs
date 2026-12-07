using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NexusMods.MnemonicDB.Abstractions;

namespace NexusMods.MnemonicDB.Storage;

/// <summary>
/// Export and import of the whole database, in MnemonicDB's export format ("MDBX" version 1: chunks of index
/// segments, one index per chunk). The Rust database reads and writes it.
/// </summary>
public sealed partial class DatomStore
{
    /// <summary>
    /// Exports the database to the given stream
    /// </summary>
    public async Task ExportAsync(Stream stream)
    {
        await Task.Yield();
        var exported = _database.Export(stream);
        Logger.LogInformation("Exported {Count} datoms", exported);
    }

    /// <summary>
    /// Imports the database from the given stream, will delete all the data in the store before importing
    /// the new data
    /// </summary>
    public async Task ImportAsync(Stream stream)
    {
        await Task.Yield();
        var imported = _database.Import(stream);
        Logger.LogInformation("Imported {Count} datoms", imported);
        CurrentSnapshot = new Snapshot(_database.Snapshot(), _attributeCache);
        _asOfTx = TxId.From(CurrentSnapshot.TxId);
        _currentDb = CurrentSnapshot.MakeDb(_asOfTx, _attributeCache);
        _attributeCache.Reset(_currentDb);
        _dbStream.OnNext(_currentDb);
    }
}
