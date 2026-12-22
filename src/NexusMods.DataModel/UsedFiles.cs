using NexusMods.Abstractions.Loadouts;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.DataModel;

/// <summary>
/// Finds the files of the file store that records in the database use. The garbage collector deletes all others.
/// </summary>
internal static class UsedFiles
{
    /// <summary>
    /// The hashes of all files in use.
    /// </summary>
    public static HashSet<Hash> Find(IDb db)
    {
        var used = new HashSet<Hash>();

        // Files of loadouts. Overrides, for example, have no library item.
        var isLoadoutValid = new Dictionary<LoadoutId, bool>();
        foreach (var loadoutFile in LoadoutFile.All(db))
        {
            var loadoutItem = new LoadoutItem.ReadOnly(db, loadoutFile.Id);
            if (!isLoadoutValid.TryGetValue(loadoutItem.LoadoutId, out var isValid))
            {
                isValid = loadoutItem.Loadout.IsValid();
                isLoadoutValid[loadoutItem.LoadoutId] = isValid;
            }

            if (isValid) used.Add(loadoutFile.Hash);
        }

        // The library: the files of every added archive, and added files that aren't archives. Archives
        // inside an added archive are stored as well; an added archive itself isn't, so listing it does nothing. This
        // relies on every stored file of the library having a LibraryFile.
        foreach (var file in LibraryFile.All(db))
            used.Add(file.Hash);

        // Backups, such as original game files that a mod replaces
        foreach (var file in GameBackedUpFile.All(db))
            used.Add(file.Hash);

        return used;
    }
}
