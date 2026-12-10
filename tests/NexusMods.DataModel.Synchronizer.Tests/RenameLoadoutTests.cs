using System.Reactive.Linq;
using FluentAssertions;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Games.TestFramework;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

public class RenameLoadoutTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<RenameLoadoutTests>(helper)
{
    [Fact]
    public async Task RenamingKeepsTheSameAppliedLoadoutAndItsMods()
    {
        var loadout = await CreateLoadout();
        await CreateCollection(loadout.LoadoutId, "My Collection");
        loadout = await Synchronizer.Synchronize(Refresh(loadout));

        var shortName = loadout.ShortName;
        var itemIds = ItemIds(loadout);
        itemIds.Should().NotBeEmpty();

        var renamed = await LoadoutManager.RenameLoadout(loadout.LoadoutId, "  Night City run  ");

        renamed.Name.Should().Be("Night City run", "the name is trimmed");
        renamed.Id.Should().Be(loadout.Id);

        // Read back from the committed database, like the app does after a restart
        var stored = Loadout.Load(Connection.Db, loadout.LoadoutId);
        stored.Name.Should().Be("Night City run");
        stored.ShortName.Should().Be(shortName);
        ItemIds(stored).Should().BeEquivalentTo(itemIds);
        Loadout.All(Connection.Db).Count(l => l.IsVisible()).Should().Be(1, "renaming doesn't create a loadout");

        var lastApplied = await SynchronizerService.LastAppliedRevisionFor(GameInstallation).FirstAsync();
        lastApplied.Id.Should().Be(loadout.LoadoutId, "the loadout is still the applied one");
        var status = await (await SynchronizerService.StatusForLoadout(loadout.LoadoutId))
            .FirstAsync(s => s != LoadoutSynchronizerState.Pending);
        status.Should().Be(LoadoutSynchronizerState.Current, "a new name doesn't change the game folder");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankNameIsRejectedAndLeavesTheNameUnchanged(string name)
    {
        var loadout = await CreateLoadout();

        var act = async () => await LoadoutManager.RenameLoadout(loadout.LoadoutId, name);

        await act.Should().ThrowAsync<ArgumentException>();
        Loadout.Load(Connection.Db, loadout.LoadoutId).Name.Should().Be(loadout.Name);
    }

    private static EntityId[] ItemIds(Loadout.ReadOnly loadout)
        => LoadoutItem.FindByLoadout(loadout.Db, loadout).Select(item => item.Id).ToArray();
}
