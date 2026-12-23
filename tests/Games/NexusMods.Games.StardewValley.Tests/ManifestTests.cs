using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Diagnostics;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.StardewValley.Emitters;
using NexusMods.Games.StardewValley.Installers;
using NexusMods.Games.StardewValley.Models;
using NexusMods.Games.StardewValley.WebAPI;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using StardewModdingAPI;
using Xunit.Abstractions;

namespace NexusMods.Games.StardewValley.Tests;

/// <summary>
/// The dependency check with mods that no installer marked as SMAPI mods, as a FOMOD installer or a collection leaves them.
/// </summary>
public class ManifestTests(ITestOutputHelper helper) : ALoadoutDiagnosticEmitterTest<ManifestTests, StardewValley, DependencyDiagnosticEmitter>(helper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddStardewValley()
            .AddUniversalGameLocator<StardewValley>(new Version("1.6.14"))
            .AddSingleton<ISMAPIWebApi, NoWebApi>();
    }

    private async Task<Loadout.ReadOnly> CreateLoadoutWithSMAPI()
    {
        var loadout = await CreateLoadout();
        using var tx = Connection.BeginTransaction();
        _ = new SMAPILoadoutItem.New(tx, out var id)
        {
            Version = "4.1.10",
            LoadoutItemGroup = new LoadoutItemGroup.New(tx, id)
            {
                IsGroup = true,
                LoadoutItem = new LoadoutItem.New(tx, id) { Name = "SMAPI", LoadoutId = loadout },
            },
        };
        // The stubbed version isn't one SMAPI can read
        tx.Add(loadout.Id, Loadout.GameVersion, VanityVersion.From("1.6.14"));
        await tx.Commit();
        return loadout.Rebase();
    }

    private async Task<LoadoutItemGroupId> AddMod(Loadout.ReadOnly loadout, string folder, string manifest)
    {
        var bytes = Encoding.UTF8.GetBytes(manifest);
        await FileStore.BackupFiles([new ArchivedFileEntry(new MemoryStreamFactory("manifest.json", new MemoryStream(bytes)), bytes.xxHash3(), Size.FromLong(bytes.Length))]);

        using var tx = Connection.BeginTransaction();
        var group = AddEmptyGroup(tx, loadout, folder);
        AddFile(tx, loadout, group, new GamePath(LocationId.Game, folder == "" ? "Mods/manifest.json" : $"Mods/{folder}/manifest.json"), manifest);
        return (await tx.Commit())[group];
    }

    private static string Manifest(string? id, string version = "1.0.0", string? dependency = null, string? minimumVersion = null)
    {
        var uniqueId = id is null ? "" : $"\"UniqueID\": \"{id}\", ";
        var minimum = minimumVersion is null ? "" : $", \"MinimumVersion\": \"{minimumVersion}\"";
        var dependencies = dependency is null ? "" : $", \"Dependencies\": [ {{ \"UniqueID\": \"{dependency}\"{minimum} }} ]";
        return $"{{ {uniqueId}\"Name\": \"Test\", \"Version\": \"{version}\", \"EntryDll\": \"Test.dll\"{dependencies} }}";
    }

    [Fact]
    public async Task ADependencyIsFoundWhicheverInstallerPutItThere()
    {
        var loadout = await CreateLoadoutWithSMAPI();
        await AddMod(loadout, "User", Manifest("Test.User", dependency: "Test.Framework"));
        (await GetSingleDiagnostic(loadout)).Should().BeOfType<Diagnostic<Diagnostics.MissingRequiredDependencyMessageData>>();

        await AddMod(loadout, "Group/Framework", Manifest("Test.Framework"));
        await ShouldHaveNoDiagnostics(loadout);
    }

    [Fact]
    public async Task ManifestsThatSMAPIDoesNotReadAreNotMods()
    {
        var loadout = await CreateLoadoutWithSMAPI();
        await AddMod(loadout, "User", Manifest("Test.User", dependency: "Test.Framework"));
        // Directly in the Mods folder
        await AddMod(loadout, "", Manifest("Test.Framework"));
        (await GetSingleDiagnostic(loadout)).Should().BeOfType<Diagnostic<Diagnostics.MissingRequiredDependencyMessageData>>();
    }

    [Fact]
    public async Task AnInvalidManifestIsReportedAndDoesNotHideTheOtherProblems()
    {
        var loadout = await CreateLoadoutWithSMAPI();
        await AddMod(loadout, "User", Manifest("Test.User", dependency: "Test.Framework"));
        var broken = await AddMod(loadout, "Broken", Manifest(id: null));

        var diagnostics = await GetAllDiagnostics(loadout);
        diagnostics.Should().HaveCount(2);
        diagnostics.OfType<Diagnostic<Diagnostics.MissingRequiredDependencyMessageData>>().Should().ContainSingle();
        var invalid = diagnostics.OfType<Diagnostic<Diagnostics.InvalidManifestMessageData>>().Should().ContainSingle().Which.MessageData;
        invalid.SMAPIMod.DataId.Should().Be(broken);
        invalid.Reason.Should().Contain("UniqueID");
    }

    [Fact]
    public async Task AnOutdatedDependencyIsFoundWhateverTheCaseOfItsId()
    {
        var loadout = await CreateLoadoutWithSMAPI();
        await AddMod(loadout, "User", Manifest("Test.User", dependency: "test.FRAMEWORK", minimumVersion: "2.0.0"));
        await AddMod(loadout, "Framework", Manifest("Test.Framework", version: "1.0.0"));

        (await GetSingleDiagnostic(loadout)).Should().BeOfType<Diagnostic<Diagnostics.RequiredDependencyIsOutdatedMessageData>>();
    }

    [Fact]
    public async Task AModWithoutItsOwnFolderGetsOne()
    {
        var loadout = await CreateLoadout();
        await using var file = await CreateTestArchive(new Dictionary<RelativePath, byte[]>
        {
            { "manifest.json", Encoding.UTF8.GetBytes(Manifest("Test.Mod")) },
            { "assets/image.png", [1] },
        });
        var archive = await RegisterLocalArchive(file.Path);
        var result = await LoadoutManager.InstallItem(archive.AsLibraryFile().AsLibraryItem(), loadout, installer: ServiceProvider.GetRequiredService<GenericInstaller>());

        result.LoadoutItemGroup!.Value.Children.OfTypeLoadoutItemWithTargetPath()
            .Select(item => item.TargetPath.Item3.ToString())
            .Should().BeEquivalentTo("Mods/Test.Mod/manifest.json", "Mods/Test.Mod/assets/image.png");
    }

    private sealed class NoWebApi : ISMAPIWebApi
    {
        public Task<IReadOnlyDictionary<string, SMAPIWebApiMod>> GetModDetails(IOSInformation os, ISemanticVersion gameVersion, ISemanticVersion smapiVersion, string[] smapiIDs)
            => Task.FromResult<IReadOnlyDictionary<string, SMAPIWebApiMod>>(new Dictionary<string, SMAPIWebApiMod>());

        public void Dispose() { }
    }
}
