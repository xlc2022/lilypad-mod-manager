using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Diagnostics;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.Larian.BaldursGate3;
using NexusMods.Games.Larian.BaldursGate3.Emitters;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.Games.Larian.Tests.BaldursGate3;

public class DependencyDiagnosticEmitterTests(ITestOutputHelper outputHelper)
    : ALoadoutDiagnosticEmitterTest<DependencyDiagnosticEmitterTests, Larian.BaldursGate3.BaldursGate3, DependencyDiagnosticEmitter>(outputHelper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddBaldursGate3()
            .AddUniversalGameLocator<Larian.BaldursGate3.BaldursGate3>(new Version("1.6.1"));
    }

    private async Task AddPak(Loadout.ReadOnly loadout, string name, byte[] pak, LoadoutItemGroupId? parent = null)
    {
        var hash = pak.xxHash3();
        var size = Size.FromLong(pak.Length);
        await FileStore.BackupFiles([new ArchivedFileEntry(new MemoryStreamFactory(name, new MemoryStream(pak)), hash, size)]);

        using var tx = Connection.BeginTransaction();
        var group = AddEmptyGroup(tx, loadout, name, parent);
        _ = new LoadoutFile.New(tx, out var id)
        {
            Hash = hash,
            Size = size,
            LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, id)
            {
                TargetPath = new GamePath(Bg3Constants.ModsLocationId, $"{name}.pak").ToGamePathParentTuple(loadout.Id),
                LoadoutItem = new LoadoutItem.New(tx, id) { Name = name, LoadoutId = loadout, ParentId = group },
            },
        };
        await tx.Commit();
    }

    [Fact]
    public async Task ModsInADisabledCollectionDoNotCount()
    {
        var loadout = await CreateLoadout();
        await AddPak(loadout, "User", PakFileBuilder.Create(("Mods/User/meta.lsx", PakFileBuilder.Meta("User", "user-id", ("Library", "library-id")))));

        var collection = await CreateCollection(loadout, "Libraries");
        await AddPak(loadout, "Library", PakFileBuilder.Create(("Mods/Library/meta.lsx", PakFileBuilder.Meta("Library", "library-id"))), collection.AsLoadoutItemGroup().LoadoutItemGroupId);
        await ShouldHaveNoDiagnostics(loadout);

        await DisableItem(collection);
        (await GetSingleDiagnostic(loadout)).Title.Should().Be("Missing required dependency");
    }

    [Fact]
    public async Task APakThatCannotBeReadIsReported()
    {
        var loadout = await CreateLoadout();
        await AddPak(loadout, "Broken", PakFileBuilder.Create(("Mods/Broken/meta.lsx", "<save>")));
        (await GetSingleDiagnostic(loadout)).Id.Number.Should().Be(3);
    }
}
