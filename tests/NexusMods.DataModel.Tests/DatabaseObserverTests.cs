using System.Reactive.Linq;
using DynamicData;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.Query;
using NexusMods.MnemonicDB.Storage;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.Resources;
using Xunit.DependencyInjection;

namespace NexusMods.DataModel.Tests;

/// <summary>
/// Everything that follows the database: observers, live queries and readers. One that fails must not stop the others,
/// and one that is no longer used must not cost anything.
/// </summary>
public sealed class DatabaseObserverTests : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly ServiceProvider _provider;
    private readonly QueryEngine _queryEngine;
    private readonly DatomStore _store;
    private readonly IConnection _connection;

    public DatabaseObserverTests(ITestOutputHelperAccessor output)
    {
        // Services and a database of its own: other tests change the shared database at the same time, and the query
        // functions among the services can only be registered with one query engine at a time
        _provider = Startup.AddServices(new ServiceCollection().AddSingleton(output)).BuildServiceProvider();
        _queryEngine = new QueryEngine(_provider);
        _store = new DatomStore(NullLogger<DatomStore>.Instance, DatomStoreSettings.InMemory);
        _connection = new Connection(NullLogger<Connection>.Instance, _store, _provider, [], _queryEngine);
    }

    public async ValueTask DisposeAsync()
    {
        _connection.Dispose();
        _store.Dispose();
        await _queryEngine.DisposeAsync();
        await _provider.DisposeAsync();
    }

    [Fact]
    public async Task AFailingRevisionObserverGetsTheErrorAndStopsNothingElse()
    {
        var expected = new InvalidOperationException("Expected failure");
        var fail = false;
        var calls = 0;
        Exception? error = null;
        using var failing = _connection.Revisions.Subscribe(_ =>
        {
            calls++;
            if (fail) throw expected;
        }, e => error = e);

        TxId seen = default;
        using var other = _connection.Revisions.Subscribe(db => seen = db.BasisTxId);

        fail = true;
        calls = 0;
        await AddName("First").WaitAsync(Timeout);
        var last = await AddName("Second").WaitAsync(Timeout);

        await Eventually(() => seen == last.Db.BasisTxId);
        error.Should().BeSameAs(expected);
        calls.Should().Be(1, "its subscription ended with the error");
    }

    [Fact]
    public async Task AFailingDatomObserverGetsTheErrorAndStopsNothingElse()
    {
        var id = await AddItem("First");
        var slice = SliceDescriptor.Create(id);

        var expected = new InvalidOperationException("Expected failure");
        var fail = false;
        Exception? error = null;
        var ready = 0;
        using var failing = _connection.ObserveDatoms(slice).Subscribe(_ =>
        {
            ready++;
            if (fail) throw expected;
        }, e => error = e);

        var changes = 0;
        using var other = _connection.ObserveDatoms(slice).Subscribe(_ => changes++);
        await Eventually(() => ready == 1 && changes == 1);

        fail = true;
        await Rename(id, "Second").WaitAsync(Timeout);
        await Rename(id, "Third").WaitAsync(Timeout);

        await Eventually(() => changes == 3);
        error.Should().BeSameAs(expected);
        ready.Should().Be(2, "its subscription ended with the error");
    }

    [Fact]
    public async Task AnObserverThatFailsOnItsFirstDataLeavesTheOthersWithTheirs()
    {
        var slice = SliceDescriptor.Create(await AddItem("First"));

        // Holds up the event thread, so that it gets all the observers below at once
        using var gate = new ManualResetEventSlim();
        using var blocking = _connection.ObserveDatoms(slice).Subscribe(_ => gate.Wait(Timeout));

        const int count = 64;
        var received = 0;
        var failed = 0;
        var subscriptions = Enumerable.Range(0, count).Select(i => _connection.ObserveDatoms(slice).Subscribe(_ =>
        {
            if (i % 8 == 0) throw new InvalidOperationException("Expected failure");
            Interlocked.Increment(ref received);
        }, _ => Interlocked.Increment(ref failed))).ToArray();
        gate.Set();

        await Eventually(() => received == count - count / 8 && failed == count / 8);
        foreach (var subscription in subscriptions) subscription.Dispose();
    }

    [Fact]
    public async Task LiveQueriesStopWithTheirSubscription()
    {
        await AddItem("First");
        var liveQueries = _connection.DuckDBQueryEngine.LiveQueryUpdater.Value;
        var before = liveQueries.Count;

        var subscription = ObserveNames().Subscribe();
        liveQueries.Count.Should().Be(before + 1);

        subscription.Dispose();
        liveQueries.Count.Should().Be(before);
    }

    [Fact]
    public async Task AFailingLiveQueryStopsNothingElseAndRunsAgainAfterTheNextChange()
    {
        await AddItem("First");

        var seen = new List<long>();
        using var failing = _connection.Query<(int Key, long Count)>($"""
                SELECT 1, CASE WHEN COUNT(*) = 2 THEN CAST(error('Expected failure') AS BIGINT) ELSE COUNT(*) END
                FROM mdb_LoadoutItem(Db=>{_connection})
                """)
            .Observe(row => row.Key)
            .Subscribe(changes => seen.AddRange(changes.Select(change => change.Current.Count)));

        // Before and after, because the queries run in no particular order
        var counts = new int[2];
        using var first = ObserveNames().Subscribe(changes => counts[0] += changes.Adds);
        using var second = ObserveNames().Subscribe(changes => counts[1] += changes.Adds);

        await AddItem("Second");
        await _connection.FlushQueries().WaitAsync(Timeout);
        seen.Should().Equal(1);
        counts.Should().Equal(2, 2);

        await AddItem("Third");
        await _connection.FlushQueries().WaitAsync(Timeout);
        seen.Should().Equal(1, 3);
        counts.Should().Equal(3, 3);
    }

    [Fact]
    public async Task ALiveQuerySubscriberThatThrowsGetsTheErrorAndStopsNothingElse()
    {
        await AddItem("First");

        var expected = new InvalidOperationException("Expected failure");
        var fail = false;
        Exception? error = null;
        using var failing = ObserveNames().Subscribe(_ =>
        {
            if (fail) throw expected;
        }, e => error = e);
        var count = 0;
        using var other = ObserveNames().Subscribe(changes => count += changes.Adds);

        fail = true;
        await AddItem("Second");
        await _connection.FlushQueries().WaitAsync(Timeout);
        await AddItem("Third");
        await _connection.FlushQueries().WaitAsync(Timeout);

        error.Should().BeSameAs(expected);
        count.Should().Be(3);
    }

    [Fact]
    public async Task LiveQueriesReportOnlyRowsThatChanged()
    {
        var id = await AddItem("First");
        await AddItem("Second");

        var seen = new List<(ChangeReason, string)>();
        using var subscription = ObserveNames().Subscribe(changes => seen.AddRange(changes.Select(c => (c.Reason, c.Current.Name))));
        seen.Clear();

        await AddItem("Third");
        await _connection.FlushQueries().WaitAsync(Timeout);
        seen.Should().Equal((ChangeReason.Add, "Third"));

        await Rename(id, "Changed");
        await _connection.FlushQueries().WaitAsync(Timeout);
        seen.Should().Equal((ChangeReason.Add, "Third"), (ChangeReason.Update, "Changed"));
    }

    [Fact]
    public async Task DisposedReadersLetTheDatabaseCompactWhenItCloses()
    {
        await using var folder = _provider.GetRequiredService<TemporaryFileManager>().CreateFolder();
        var logger = new ListLogger<DatomStore>();
        using (var store = new DatomStore(logger, new DatomStoreSettings { Path = folder.Path / "test.db" }))
        using (var connection = new Connection(NullLogger<Connection>.Instance, store, _provider, []))
        {
            using var tx = connection.BeginTransaction();
            for (var i = 0; i < 10; i++) tx.Add(tx.TempId(), LoadoutItem.Name, $"Name {i}");
            await tx.Commit();

            var slice = SliceDescriptor.Create(LoadoutItem.Name, connection.AttributeCache);
            using (var partlyRead = connection.Db.LightweightDatoms(slice)) partlyRead.MoveNext().Should().BeTrue();
            using (connection.Db.LightweightDatoms(slice)) { }
            using (var fullyRead = connection.Db.LightweightDatoms(slice))
            {
                while (fullyRead.MoveNext()) { }
            }
        }

        logger.Messages.Should().NotContain(message => message.Contains("closed without compacting"));
        logger.Messages.Should().Contain(message => message.Contains("Compacted and closed"));
    }

    [Fact]
    public void AConnectionThatCantPrepareTheDatabaseIsAnError()
    {
        var store = new DatomStore(NullLogger<DatomStore>.Instance, DatomStoreSettings.InMemory);
        store.Dispose();

        var act = () => new Connection(NullLogger<Connection>.Instance, store, _provider, []);
        act.Should().Throw<Exception>();
    }

    [Fact]
    public async Task ReloadingAnExpiredResourceRemovesTheOldOne()
    {
        using var tx = _connection.BeginTransaction();
        var pageId = tx.TempId();
        tx.Add(pageId, NexusModsModPageMetadata.Name, "Page");
        pageId = (await tx.Commit())[pageId];

        var inner = new CountingLoader();
        var loader = new PersistedDbResourceLoader<EntityId>(
            _connection,
            NexusModsModPageMetadata.ThumbnailResource,
            identifierToHash: static _ => Hash.From(1),
            identifierToEntityId: static id => id,
            partitionId: default,
            expiresAfter: TimeSpan.FromDays(-1),
            innerLoader: inner);

        for (byte i = 1; i <= 3; i++)
        {
            var resource = await loader.LoadResourceAsync(pageId, CancellationToken.None);
            resource.Data.Should().Equal(i);
        }

        PersistedDbResource.All(_connection.Db).Should().ContainSingle().Which.Data.ToArray().Should().Equal(3);
        _connection.History().Datoms(SliceDescriptor.Create(PersistedDbResource.Data, _connection.AttributeCache))
            .Should().ContainSingle("the history holds the data too");
    }

    [Fact]
    public async Task OnlyChangesThatConcernALoadoutUpdateIt()
    {
        using var tx = _connection.BeginTransaction();
        var installation = tx.TempId();
        tx.Add(installation, GameInstallMetadata.Path, "/game");
        var loadout = AddLoadout("First");
        var other = AddLoadout("Second");
        var result = await tx.Commit();
        (installation, loadout, other) = (result[installation], result[loadout], result[other]);

        var updates = 0;
        using var subscription = LoadoutQueries2.RevisionsWithChildUpdates(_connection, loadout).Subscribe(_ => updates++);
        await _connection.FlushQueries().WaitAsync(Timeout);
        updates.Should().Be(1);

        await AddItem("Mod in the other loadout", other);
        await _connection.FlushQueries().WaitAsync(Timeout);
        updates.Should().Be(1);

        await AddItem("Mod in this loadout", loadout);
        await _connection.FlushQueries().WaitAsync(Timeout);
        updates.Should().Be(2);

        // Scanning or synchronizing the game folder changes the installation, not the loadout
        using var scanTx = _connection.BeginTransaction();
        scanTx.Add(installation, GameInstallMetadata.LastScannedDiskStateTransaction, EntityId.From(_connection.Db.BasisTxId.Value));
        await scanTx.Commit();
        await _connection.FlushQueries().WaitAsync(Timeout);
        updates.Should().Be(3);

        EntityId AddLoadout(string name)
        {
            return new Loadout.New(tx)
            {
                Name = name,
                ShortName = name,
                InstallationId = installation,
                Revision = 0,
                LoadoutKind = LoadoutKind.Default,
                LocatorIds = [],
                GameVersion = VanityVersion.From("1.0"),
            }.Id;
        }
    }

    private IObservable<IChangeSet<(EntityId Id, string Name), EntityId>> ObserveNames() =>
        _connection.Query<(EntityId Id, string Name)>($"SELECT Id, Name FROM mdb_LoadoutItem(Db=>{_connection})").Observe(row => row.Id);

    private async Task<EntityId> AddItem(string name, EntityId? loadout = null)
    {
        using var tx = _connection.BeginTransaction();
        var id = tx.TempId();
        _ = new LoadoutItem.New(tx, id) { LoadoutId = loadout ?? EntityId.From(1), Name = name };
        return (await tx.Commit())[id];
    }

    private async Task<ICommitResult> AddName(string name)
    {
        using var tx = _connection.BeginTransaction();
        tx.Add(tx.TempId(), LoadoutItem.Name, name);
        return await tx.Commit();
    }

    private async Task Rename(EntityId id, string name)
    {
        using var tx = _connection.BeginTransaction();
        tx.Add(id, LoadoutItem.Name, name);
        await tx.Commit();
    }

    private static async Task Eventually(Func<bool> condition)
    {
        using var source = new CancellationTokenSource(Timeout);
        while (!condition()) await Task.Delay(20, source.Token);
    }

    private sealed class CountingLoader : IResourceLoader<EntityId, byte[]>
    {
        private byte _count;

        public ValueTask<Resource<byte[]>> LoadResourceAsync(EntityId resourceIdentifier, CancellationToken cancellationToken)
            => ValueTask.FromResult(new Resource<byte[]> { Data = [++_count] });
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Messages) Messages.Add(formatter(state, exception));
        }
    }
}
