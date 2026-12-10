using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.RedEngine.Cyberpunk2077.Models;
using NexusMods.Games.RedEngine.Cyberpunk2077.SortOrder;
using NexusMods.Games.TestFramework;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;
using SortOrder = NexusMods.Abstractions.Loadouts.SortOrder;

namespace NexusMods.Games.RedEngine.Tests;

/// <summary>
/// Deleting a loadout while the load order manager keeps its load orders up to date. The app can show an
/// "Unhandled Exception" dialog for an error-level log, so check the logs from the load order and storage paths.
/// </summary>
public class LoadOrderDeleteTests : ACyberpunkIsolatedGameTest<LoadOrderDeleteTests>
{
    // Field initializers run before the base constructor, which builds the services with AddServices.
    private readonly ErrorLogCapture _errors = new();

    public LoadOrderDeleteTests(ITestOutputHelper helper) : base(helper) { }

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services).AddSingleton<ILoggerProvider>(_errors);
    }

    [Fact]
    public async Task DeletingALoadoutRemovesItsSavedLoadOrderAndKeepsTheOthers()
    {
        var sortOrderManager = InitAndGetSortOrderManager();
        var variety = ServiceProvider.GetRequiredService<RedModSortOrderVariety>();

        var kept = await AddRedMods(await CreateLoadout());
        var deleted = await AddRedMods(await CreateLoadout());
        var keptOrderId = await SaveAChangedLoadOrder(sortOrderManager, variety, kept.LoadoutId);
        var deletedOrderId = await SaveAChangedLoadOrder(sortOrderManager, variety, deleted.LoadoutId);
        var keptOrderBefore = Names(variety, keptOrderId);

        await DeleteLoadoutAsync(deleted.LoadoutId);
        (await WaitUntil(() => !SortOrder.FindByLoadout(Connection.Db, deleted.LoadoutId).Any()))
            .Should().BeTrue("the load order manager removes the load orders of a deleted loadout");

        // Deleting the loadout also removes its items, which the manager's item handler sees too. That handler
        // can run after the loadout handler has removed the load order, and then makes this call:
        await sortOrderManager.UpdateLoadOrders(deleted.LoadoutId);

        SortOrder.FindByLoadout(Connection.Db, deleted.LoadoutId).Should().BeEmpty("a deleted loadout keeps no load order");
        Connection.Db.Datoms(SortOrderItem.ParentSortOrder, deletedOrderId).Should().BeEmpty();
        Loadout.Load(Connection.Db, deleted.LoadoutId).IsValid().Should().BeFalse();

        Loadout.Load(Connection.Db, kept.LoadoutId).IsValid().Should().BeTrue();
        Names(variety, keptOrderId).Should().Equal(keptOrderBefore, "the other loadout's saved order is untouched");
        _errors.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task DeletingALoadoutRemovesEveryLoadOrderItHad()
    {
        var sortOrderManager = InitAndGetSortOrderManager();
        var variety = ServiceProvider.GetRequiredService<RedModSortOrderVariety>();

        var loadout = await AddRedMods(await CreateLoadout());
        await SaveAChangedLoadOrder(sortOrderManager, variety, loadout.LoadoutId);

        // Older builds could create a second order for the same owner during a race.
        using (var tx = Connection.BeginTransaction())
        {
            var duplicate = new SortOrder.New(tx)
            {
                LoadoutId = loadout.LoadoutId,
                ParentEntity = loadout.LoadoutId,
                SortOrderTypeId = variety.SortOrderVarietyId.Value,
            };
            _ = new RedModSortOrder.New(tx, duplicate)
            {
                SortOrder = duplicate,
                IsMarker = true,
            };
            await tx.Commit();
        }
        SortOrder.FindByLoadout(Connection.Db, loadout.LoadoutId).Should().HaveCountGreaterThan(1);

        await DeleteLoadoutAsync(loadout.LoadoutId);

        (await WaitUntil(() => !SortOrder.FindByLoadout(Connection.Db, loadout.LoadoutId).Any()))
            .Should().BeTrue("every load order of a deleted loadout is removed");
        _errors.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task SavingALoadOrderThatWasDeletedMeanwhileIsNotAnError()
    {
        var sortOrderManager = InitAndGetSortOrderManager();
        var variety = ServiceProvider.GetRequiredService<RedModSortOrderVariety>();

        var loadout = await AddRedMods(await CreateLoadout());
        var orderId = await SaveAChangedLoadOrder(sortOrderManager, variety, loadout.LoadoutId);
        var first = variety.GetSortOrderItems(orderId, Connection.Db).MinBy(item => item.SortIndex)!;

        // An update that started before the load order was deleted, and saves after: what happens when a loadout
        // is deleted while the manager is updating its load order.
        var dbBeforeDelete = Connection.Db;
        await variety.DeleteSortOrder(orderId);
        await variety.MoveItemDelta(orderId, first.Key, 1, db: dbBeforeDelete);

        SortOrder.Load(Connection.Db, orderId).IsValid().Should().BeFalse();
        Connection.Db.Datoms(SortOrderItem.ParentSortOrder, orderId).Should().BeEmpty("nothing of the deleted order is written back");
        _errors.Messages.Should().BeEmpty();
    }

    private static string[] Names(RedModSortOrderVariety variety, SortOrderId sortOrderId, IDb? db = null)
    {
        return variety.GetSortOrderItems(sortOrderId, db)
            .OrderBy(item => item.SortIndex)
            .Select(item => item.DisplayName)
            .ToArray();
    }

    /// <summary>
    /// Brings the loadout's REDmod load order up to date and saves a user change to it, so it has items of its own.
    /// </summary>
    private async Task<SortOrderId> SaveAChangedLoadOrder(ISortOrderManager sortOrderManager, RedModSortOrderVariety variety, LoadoutId loadoutId)
    {
        await sortOrderManager.UpdateLoadOrders(loadoutId);
        var sortOrderId = variety.GetSortOrderIdFor(loadoutId).Value;

        var items = variety.GetSortOrderItems(sortOrderId, Connection.Db);
        items.Should().HaveCountGreaterThan(2);
        var first = items.MinBy(item => item.SortIndex)!;
        await variety.MoveItemDelta(sortOrderId, first.Key, 2);

        Names(variety, sortOrderId, Connection.Db)[2].Should().Be(first.DisplayName, "the change is saved");
        return sortOrderId;
    }

    private static async Task<bool> WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) return false;
            await Task.Delay(50);
        }
        return true;
    }

    private async Task<Loadout.ReadOnly> AddRedMods(Loadout.ReadOnly loadout)
    {
        await using var tempDir = TemporaryFileManager.CreateFolder();
        foreach (var file in new[] { "one_mod.7z", "several_red_mods.7z" })
        {
            var sourcePath = FileSystem.GetKnownPath(KnownPath.EntryDirectory).Combine("LibraryArchiveInstallerTests/Resources/" + file);
            var copyPath = tempDir.Path.Combine(file);
            // A copy, so other tests using the same archive don't see it in use
            File.Copy(sourcePath.ToString(), copyPath.ToString(), overwrite: true);

            var libraryArchive = await RegisterLocalArchive(copyPath);
            await LoadoutManager.InstallItem(libraryArchive.AsLibraryFile().AsLibraryItem(), loadout);
        }

        return loadout.Rebase();
    }

    private sealed class ErrorLogCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public string[] Messages => _messages.ToArray();

        public ILogger CreateLogger(string categoryName) => categoryName is
            "NexusMods.Abstractions.Games.ASortOrderVariety" or "NexusMods.Abstractions.Games.SortOrderManager" or "NexusMods.MnemonicDB.Storage.DatomStore"
                ? new Logger(this, categoryName)
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Dispose() { }

        private sealed class Logger(ErrorLogCapture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;
                owner._messages.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception?.Message}");
            }
        }
    }
}
