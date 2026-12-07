using System.Reactive.Linq;
using DynamicData;
using FluentAssertions;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.TestFramework;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.Query;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;

namespace NexusMods.DataModel.Tests;

/// <summary>
/// The parts of the database that the Rust store now does for the C# library: the history and as-of views, and the
/// change feed that observers get.
/// </summary>
public class DatabaseViewTests(IServiceProvider provider) : AGameTest<Cyberpunk2077Game>(provider)
{
    [Fact]
    public async Task AsOfAndHistoryShowPastValues()
    {
        var loadout = await CreateLoadout();

        using var tx1 = Connection.BeginTransaction();
        var itemId = tx1.TempId();
        _ = new LoadoutItem.New(tx1, itemId) { LoadoutId = loadout, Name = "First" };
        var r1 = await tx1.Commit();
        itemId = r1[itemId];

        using var tx2 = Connection.BeginTransaction();
        tx2.Add(itemId, LoadoutItem.Name, "Second");
        var r2 = await tx2.Commit();

        using var tx3 = Connection.BeginTransaction();
        tx3.Add(itemId, LoadoutItem.Name, "Third");
        await tx3.Commit();

        Name(Connection.AsOf(r1.Db.BasisTxId)).Should().Be("First");
        Name(Connection.AsOf(r2.Db.BasisTxId)).Should().Be("Second");
        Name(Connection.Db).Should().Be("Third");

        // The history holds every value with its retraction, in EAVT order (by value, then transaction).
        var history = Connection.History().Datoms(SliceDescriptor.Create(itemId))
            .Where(d => d.A == Connection.AttributeCache.GetAttributeId(LoadoutItem.Name.Id))
            .Select(d => (LoadoutItem.Name.ReadValue(d.ValueSpan, d.Prefix.ValueTag, Connection.AttributeResolver), d.IsRetract))
            .ToArray();
        history.Should().Equal(("First", false), ("First", true), ("Second", false), ("Second", true), ("Third", false));

        string Name(IDb db) => LoadoutItem.Load(db, itemId).Name;
    }

    [Fact]
    public async Task ObserversGetAddsUpdatesAndRemovals()
    {
        var loadout = await CreateLoadout();

        using var tx1 = Connection.BeginTransaction();
        var itemId = tx1.TempId();
        _ = new LoadoutItem.New(tx1, itemId) { LoadoutId = loadout, Name = "First" };
        var r1 = await tx1.Commit();
        itemId = r1[itemId];

        var nameAttr = Connection.AttributeCache.GetAttributeId(LoadoutItem.Name.Id);
        var seen = new List<(ChangeReason Reason, string Value)>();
        using var subscription = Connection.ObserveDatoms(SliceDescriptor.Create(itemId))
            .Subscribe(changes =>
            {
                lock (seen)
                {
                    foreach (var change in changes)
                    {
                        if (change.Current.A != nameAttr) continue;
                        seen.Add((change.Reason, LoadoutItem.Name.ReadValue(change.Current.ValueSpan, change.Current.Prefix.ValueTag, Connection.AttributeResolver)));
                    }
                }
            });

        using var tx2 = Connection.BeginTransaction();
        tx2.Add(itemId, LoadoutItem.Name, "Second");
        await tx2.Commit();

        using var tx3 = Connection.BeginTransaction();
        tx3.Retract(itemId, LoadoutItem.Name, "Second");
        await tx3.Commit();

        // A change to another entity reaches nobody here.
        using var tx4 = Connection.BeginTransaction();
        var otherId = tx4.TempId();
        _ = new LoadoutItem.New(tx4, otherId) { LoadoutId = loadout, Name = "Other" };
        await tx4.Commit();

        await Task.Delay(100);
        lock (seen)
        {
            seen.Should().Equal(
                (ChangeReason.Add, "First"),
                (ChangeReason.Update, "Second"),
                (ChangeReason.Remove, "Second"));
        }
    }

    [Fact]
    public async Task QueryTablesReadModelsDatomsAndPastValues()
    {
        var loadout = await CreateLoadout();

        using var tx1 = Connection.BeginTransaction();
        var itemId = tx1.TempId();
        _ = new LoadoutItem.New(tx1, itemId) { LoadoutId = loadout, Name = "First" };
        var r1 = await tx1.Commit();
        itemId = r1[itemId];

        using var tx2 = Connection.BeginTransaction();
        tx2.Add(itemId, LoadoutItem.Name, "Second");
        tx2.Add(itemId, LoadoutItem.Disabled, Null.Instance);
        var r2 = await tx2.Commit();

        // A model function: one row per entity, a column per attribute (markers as booleans).
        Connection.Query<(string, bool, EntityId)>($"SELECT Name, Disabled, Loadout FROM mdb_LoadoutItem(Db=>{Connection}) WHERE Id = {itemId}")
            .Should().Equal(("Second", true, loadout.Id));

        // Reading an older database shows the values as they were then.
        Connection.Query<(string, bool)>($"SELECT Name, Disabled FROM mdb_LoadoutItem(Db=>{r1.Db}) WHERE Id = {itemId}")
            .Should().Equal(("First", false));

        // mdb_Datoms filtered by attribute, now and with the history.
        Connection.Query<string>($"SELECT V FROM mdb_Datoms(Db=>{Connection}, A=>'LoadoutItem/Name') WHERE E = {itemId}")
            .Should().Equal("Second");
        Connection.Query<(string, bool)>($"SELECT V, IsRetract FROM mdb_Datoms(Db=>{Connection}, A=>'LoadoutItem/Name', History=>true) WHERE E = {itemId} ORDER BY V, T")
            .Should().Equal(("First", false), ("First", true), ("Second", false));

        // Timestamps come out as DuckDB timestamps.
        var stamp = Connection.Query<long>($"SELECT epoch_ms(Timestamp) FROM mdb_Transaction(Db=>{Connection}) WHERE Id = {r2.Db.BasisTxId.Value}").Single();
        DateTimeOffset.FromUnixTimeMilliseconds(stamp).Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
    }
}
