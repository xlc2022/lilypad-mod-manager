using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Diagnostics;
using NexusMods.Games.MountAndBlade2Bannerlord.Diagnostics;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Extensions;
using NexusMods.Games.MountAndBlade2Bannerlord.Utils;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Loadouts;
using Xunit;
using Xunit.Abstractions;

namespace NexusMods.Games.MountAndBlade2Bannerlord.Tests;

public class ModuleTests(ITestOutputHelper helper) : ABannerlordTest<ModuleTests>(helper)
{
    private async Task<string[]> LaunchedModules(Loadout.ReadOnly loadout)
    {
        var tool = ServiceProvider.GetServices<ITool>().OfType<BannerlordRunGameTool>().Single();
        var args = await tool.GetBannerlordExeCommandlineArgs(loadout.Rebase(), [], CancellationToken.None);
        return args.Single(arg => arg.StartsWith("_MODULES_*")).Split('*')[1..^1];
    }

    private async Task<Diagnostic[]> Diagnose(Loadout.ReadOnly loadout)
    {
        var emitter = Game.DiagnosticEmitters.OfType<BannerlordDiagnosticEmitter>().Single();
        return await emitter.Diagnose(loadout.Rebase(), CancellationToken.None).ToArrayAsync();
    }

    [Fact]
    public async Task TheGameIsStartedWithItsOwnModulesAndTheEnabledMods()
    {
        await WriteGameModule("Native");
        await WriteGameModule("SandBoxCore");
        await WriteGameModule("NavalDLC", type: "OfficialOptional");
        await WriteGameModule("FastMode", type: "OfficialOptional");
        await WriteGameModule("Multiplayer", category: "Multiplayer");
        var loadout = await CreateLoadout();
        await InstallModule(loadout, "EnabledMod", dependsOn: "Native");
        var disabled = await InstallModule(loadout, "DisabledMod", dependsOn: "Native");
        await DisableItem(disabled);

        (await LaunchedModules(loadout)).Should().BeEquivalentTo("Native", "SandBoxCore", "NavalDLC", "EnabledMod");
    }

    [Fact]
    public async Task ADisabledModCountsAsMissingForTheModsThatNeedIt()
    {
        await WriteGameModule("Native");
        var loadout = await CreateLoadout();
        var library = await InstallModule(loadout, "Library", dependsOn: "Native");
        await InstallModule(loadout, "UserMod", dependsOn: ["Native", "Library"]);
        (await Diagnose(loadout)).Should().BeEmpty();

        await DisableItem(library);
        (await Diagnose(loadout)).Should().ContainSingle();
    }

    [Fact]
    public async Task AModuleInstalledAsPlainFilesIsStartedToo()
    {
        await WriteGameModule("Native");
        var loadout = await CreateLoadout();
        var contents = SubModule("PlainMod");
        using (var tx = Connection.BeginTransaction())
        {
            var group = AddEmptyGroup(tx, loadout, "Plain files");
            AddFile(tx, loadout, group, new GamePath(LocationId.Game, "Modules/PlainMod/SubModule.xml"), contents, out var hash, out var size);
            await FileStore.BackupFiles([new ArchivedFileEntry(new MemoryStreamFactory("SubModule.xml", new MemoryStream(Encoding.UTF8.GetBytes(contents))), hash, size)]);
            await tx.Commit();
        }

        (await LaunchedModules(loadout)).Should().Contain("PlainMod");
    }

    [Fact]
    public async Task EveryFileIsInstalledOnce()
    {
        var loadout = await CreateLoadout();
        var group = await InstallModule(loadout, "Mod",
            ("Mod/SubModule.xml", SubModule("Mod")),
            ("Mod/bin/Gaming.Desktop.x64_Shipping_Client/Mod.dll", "for Xbox"));

        // Without files for this store, the other store's are used
        group = group.Rebase();
        var module = group.Children.OfTypeLoadoutItemGroup().Single();
        module.Children.OfTypeLoadoutItemWithTargetPath().Select(item => (GamePath)item.TargetPath).Should().BeEquivalentTo([
            new GamePath(LocationId.Game, "Modules/Mod/SubModule.xml"),
            new GamePath(LocationId.Game, "Modules/Mod/bin/Win64_Shipping_Client/Mod.dll"),
        ]);
    }

    [Fact]
    public void AGameAddedFromAFolderUsesTheNormalProgram()
    {
        GamePathProvier.PrimaryLauncherFile(GameStore.ManuallyAdded).Should().Be(GamePathProvier.PrimaryLauncherFile(GameStore.Steam));
        GamePathProvier.PrimaryLauncherFile(GameStore.XboxGamePass).Should().NotBe(GamePathProvier.PrimaryLauncherFile(GameStore.Steam));
    }
}
