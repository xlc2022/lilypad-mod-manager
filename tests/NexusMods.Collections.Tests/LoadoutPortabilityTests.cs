using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.GC;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers.Conflicts;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Collections.Portability;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.RedEngine.Cyberpunk2077.SortOrder;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Native.Packaging;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.NexusModsApi;
using NexusMods.StandardGameLocators.TestHelpers;
using OneOf;
using Xunit.Abstractions;

namespace NexusMods.Collections.Tests;

public class LoadoutPortabilityTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<LoadoutPortabilityTests>(helper)
{
    private static readonly string[] RedModArchives = ["one_mod.7z", "several_red_mods.7z"];
    private AbsolutePath Executable => GameInstallation.Locations.ToAbsolutePath(GameInstallation.Game.GetPrimaryFile(GameInstallation));

    protected override Task GenerateGameFiles() => WriteExecutable("pe_product_version_250.bin");

    private Task WriteExecutable(string fixture)
    {
        var path = Executable;
        path.Parent.CreateDirectory();
        var source = FileSystem.GetKnownPath(KnownPath.EntryDirectory).Combine("Resources/" + fixture);
        File.Copy(source.ToString(), path.ToString(), overwrite: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Import_WhenTheStoreVersionIsUnknown_StillRecordsTheGameVersion()
    {
        // A setup imported on a machine whose store version isn't in the file hashes database used to be written
        // without the version attribute, and launching the game then crashed. The import now records the default
        // version, like the synchronizer does. The executable version is separate: it's used for the setup
        // metadata and warning without changing the loadout's store-based version.
        var loadout = await CreateModdedLoadout();

        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(loadout, package.Path, new LoadoutExportOptions { IncludeFingerprint = false });

        // This machine's store version isn't in the file hashes database, like Cyberpunk 2.5 on a frozen database.
        // The installation is re-located so it reports the unknown version, the way a re-located game does.
        var locator = ServiceProvider.GetServices<IGameLocator>().OfType<UniversalStubbedGameLocator<Cyberpunk2077Game>>().Single();
        locator.LocatorIds = [StubbedFileHasherService.UnknownVersionLocatorId];
        GameRegistry.ClearCache();
        GameInstallation = GameRegistry.LocateGameInstallations().Single(g => g.Game is Cyberpunk2077Game);

        var result = await new LoadoutImporter(ServiceProvider).Import(package.Path, GameInstallation);

        result.Loadout.Contains(Loadout.GameVersion).Should().BeTrue("the import always records the game version");
        result.Loadout.GameVersion.Value.ToString().Should().Be(VanityVersion.DefaultValue.Value);
        (await LoadoutImporter.ReadManifest(package.Path)).GameVersion.Should().Be("2.5");
        result.Warnings.Should().NotContain(w => w.Contains("game version"),
            "both executables are 2.5 even though the receiving store version is unknown");
    }

    [Theory]
    [InlineData("pe_product_version_250.bin", false)]
    [InlineData("pe_product_version_251.bin", true)]
    public async Task Import_OnlyWarnsWhenTheReceivingExecutableHasADifferentPatch(string receivingExecutable, bool mismatch)
    {
        var loadout = await CreateLoadout();
        await using var exported = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(loadout, exported.Path, new LoadoutExportOptions { IncludeFingerprint = false });
        var manifest = await LoadoutImporter.ReadManifest(exported.Path);
        manifest.GameVersion.Should().Be("2.5");

        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        var json = JsonSerializer.Serialize(manifest with { GameVersion = "2.50", Blobs = [] }, LoadoutPackage.JsonOptions);
        NativePackage.Write(package.Path.ToString(), json, null, []);
        await WriteExecutable(receivingExecutable);

        var result = await new LoadoutImporter(ServiceProvider).Import(package.Path, GameInstallation);
        if (mismatch)
            result.Warnings.Should().Contain(w => w.Contains("game version 2.50") && w.Contains("this machine has 2.51"));
        else
            result.Warnings.Should().NotContain(w => w.Contains("game version"));
    }

    [Fact]
    public async Task UnreadableExecutable_AsksForRepairWithoutSubstitutingAnotherVersion()
    {
        var loadout = await CreateLoadout();
        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        var exporter = new LoadoutExporter(ServiceProvider);
        var options = new LoadoutExportOptions { IncludeFingerprint = false };
        await exporter.Export(loadout, package.Path, options);
        await Executable.WriteAllTextAsync("not a Windows executable");

        await using var other = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        var export = () => exporter.Export(loadout, other.Path, options);
        await export.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Repair the game installation*");

        var result = await new LoadoutImporter(ServiceProvider).Import(package.Path, GameInstallation);
        result.Warnings.Should().Contain(w => w.Contains("Repair the game installation"));
        result.Warnings.Should().NotContain(w => w.Contains("this machine has"));
    }

    [Fact]
    public async Task ExportThenImport_RebuildsTheSameLoadout()
    {
        var loadout = await CreateModdedLoadout();
        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));

        var exporter = new LoadoutExporter(ServiceProvider);
        var exportResult = await exporter.Export(loadout, package.Path);

        exportResult.ModCount.Should().Be(RedModArchives.Length);
        exportResult.DownloadCount.Should().Be(0, "no mod in this test came from Nexus Mods");
        exportResult.EmbeddedBlobCount.Should().BeGreaterThan(0);

        var importer = new LoadoutImporter(ServiceProvider);
        var result = await importer.Import(package.Path, GameInstallation, new LoadoutImportOptions { Name = "Imported" });

        result.Loadout.Id.Should().NotBe(loadout.Id);
        result.Loadout.Name.Should().Be("Imported");
        result.ReusedFromLibrary.Should().Be(RedModArchives.Length, "the archives are already in this library");

        Describe(result.Loadout).Should().BeEquivalentTo(Describe(loadout.Rebase()));
        DescribeLoadOrder(result.Loadout).Should().Equal(DescribeLoadOrder(loadout.Rebase()));
        CountPriorities(result.Loadout).Should().Be(CountPriorities(loadout.Rebase()));

        // The imported loadout can be applied to the game folder.
        await Synchronizer.Synchronize(result.Loadout);
    }

    [Fact]
    public async Task DeletingAnImportedLoadoutRemovesItsLoadOrdersWithoutChangingTheSource()
    {
        var source = await CreateModdedLoadout();
        var sourceFiles = Describe(source);
        var sourceOrders = DescribeLoadOrder(source);
        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(source, package.Path);
        var result = await new LoadoutImporter(ServiceProvider).Import(package.Path, GameInstallation, new LoadoutImportOptions { Name = "Imported" });
        var imported = result.Loadout;
        DescribeLoadOrder(imported).Should().NotBeEmpty().And.Equal(sourceOrders);
        var orders = SortOrder.FindByLoadout(imported.Db, imported).Select(order => order.SortOrderId).ToArray();

        await LoadoutManager.DeleteLoadout(imported.LoadoutId);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (SortOrder.FindByLoadout(Connection.Db, imported).Any())
            await Task.Delay(25, timeout.Token);

        Loadout.Load(Connection.Db, imported.LoadoutId).IsValid().Should().BeFalse();
        foreach (var order in orders)
            Connection.Db.Datoms(SortOrderItem.ParentSortOrder, order).Should().BeEmpty();
        Describe(source.Rebase()).Should().BeEquivalentTo(sourceFiles);
        DescribeLoadOrder(source.Rebase()).Should().Equal(sourceOrders);
    }

    [Fact]
    public async Task Import_OnAnInstallWithoutTheMods_RestoresThemFromTheFile()
    {
        var loadout = await CreateModdedLoadout();
        var expected = Describe(loadout.Rebase());
        var expectedLoadOrder = DescribeLoadOrder(loadout.Rebase());
        var libraryItemNames = LibraryLinkedLoadoutItem.All(Connection.Db)
            .Where(x => x.AsLoadoutItemGroup().AsLoadoutItem().LoadoutId == loadout.LoadoutId)
            .Select(x => x.LibraryItem.Name)
            .ToArray();

        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(loadout, package.Path);

        // Make this install look like a different machine: no loadout, no library items, no stored files.
        var modHashes = Describe(loadout.Rebase()).Select(f => f.Hash).ToHashSet();
        await LoadoutManager.DeleteLoadout(loadout.LoadoutId);
        var libraryItems = LibraryItem.All(Connection.Db).Where(x => libraryItemNames.Contains(x.Name)).ToArray();
        await LibraryService.RemoveLibraryItems(libraryItems, GarbageCollectorRunMode.DoNotRun);
        await ServiceProvider.GetRequiredService<IGarbageCollectorRunner>().RunAsync();

        var stillStored = 0;
        foreach (var hash in modHashes)
            if (await FileStore.HaveFile(hash)) stillStored++;
        stillStored.Should().BeLessThan(modHashes.Count, "the garbage collector should have removed the mod files");

        var result = await new LoadoutImporter(ServiceProvider).Import(package.Path, GameInstallation);

        result.RestoredFromPackage.Should().BeGreaterThan(0);
        result.ReusedFromLibrary.Should().Be(0);
        Describe(result.Loadout).Should().BeEquivalentTo(expected);
        DescribeLoadOrder(result.Loadout).Should().Equal(expectedLoadOrder);

        foreach (var hash in modHashes)
            (await FileStore.HaveFile(hash)).Should().BeTrue();

        // The library items came back too, including the files inside the archives, so mods can be reinstalled.
        foreach (var name in libraryItemNames)
        {
            var item = LibraryItem.All(Connection.Db).Single(x => x.Name == name);
            LibraryArchive.Load(Connection.Db, item.Id).Children.Should().NotBeEmpty();
        }

        await Synchronizer.Synchronize(result.Loadout);
    }

    [Fact]
    public async Task Inspect_ReadsTheManifest()
    {
        var loadout = await CreateModdedLoadout();
        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(loadout, package.Path);

        var manifest = await LoadoutImporter.ReadManifest(package.Path);
        manifest.LoadoutName.Should().Be(loadout.Name);
        manifest.GameId.Should().Be(GameInstallation.Game.NexusModsGameId.Value.Value);
        manifest.FormatVersion.Should().Be(LoadoutPackage.CurrentFormatVersion);

        var contents = NativePackage.Read(package.Path.ToString());
        contents.Blobs.Should().BeEquivalentTo(manifest.Blobs.Select(b => new PackageBlobInfo(b.Hash, b.Size)));
        manifest.Blobs.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Import_RejectsFilesThatArentSetupFiles()
    {
        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await package.Path.WriteAllTextAsync("not a setup file");

        var act = () => LoadoutImporter.ReadManifest(package.Path);
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Import_RejectsOtherFormatVersions()
    {
        var loadout = await CreateModdedLoadout();
        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(loadout, package.Path, new LoadoutExportOptions { IncludeFingerprint = false });
        var manifest = await LoadoutImporter.ReadManifest(package.Path);

        foreach (var version in new[] { 1, LoadoutPackage.CurrentFormatVersion + 1 })
        {
            await using var other = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
            var json = JsonSerializer.Serialize(manifest with { FormatVersion = version, Blobs = [] }, LoadoutPackage.JsonOptions);
            NativePackage.Write(other.Path.ToString(), json, null, []);

            var act = () => LoadoutImporter.ReadManifest(other.Path);
            (await act.Should().ThrowAsync<InvalidDataException>()).WithMessage("*version*");
        }
    }

    [Fact]
    public async Task Export_OfTheAppliedLoadout_StoresAFingerprintThatMatchesThisFolder()
    {
        var loadout = await CreateModdedLoadout();
        SetupFingerprintService.IsApplied(loadout).Should().BeTrue();

        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        var exportResult = await new LoadoutExporter(ServiceProvider).Export(loadout, package.Path);

        exportResult.Fingerprint.Should().NotBeNull();
        (await LoadoutImporter.ReadManifest(package.Path)).Fingerprint.Should().Be(exportResult.Fingerprint);
        var stored = await SetupFingerprintService.ReadFromPackage(package.Path);
        stored.Should().NotBeNull();
        stored!.Files.Should().Contain(f => f.Path == "bin/x64/plugins/cyber_engine_tweaks/mods/my_tweak/init.lua");

        var service = ServiceProvider.GetRequiredService<SetupFingerprintService>();
        var same = await service.CompareWithPackage(loadout, package.Path);
        same!.Comparison.Same.Should().BeTrue();

        // Files the game writes on its own (logs) don't count; anything else does, and is reported, not refused.
        var gameFolder = GameInstallation.Locations[LocationId.Game].Path;
        gameFolder.Combine("r6/logs/redscript_rCURRENT.log").Parent.CreateDirectory();
        await gameFolder.Combine("r6/logs/redscript_rCURRENT.log").WriteAllTextAsync("log");
        (await service.CompareWithPackage(loadout, package.Path))!.Comparison.Same.Should().BeTrue();

        gameFolder.Combine("archive/pc/mod/extra.archive").Parent.CreateDirectory();
        await gameFolder.Combine("archive/pc/mod/extra.archive").WriteAllTextAsync("not in the export");
        var different = await service.CompareWithPackage(loadout, package.Path);
        different!.Comparison.Same.Should().BeFalse();
        different.Comparison.Extra.Select(f => f.Path).Should().Equal("archive/pc/mod/extra.archive");
        different.Comparison.Missing.Should().BeEmpty();
        different.Comparison.Changed.Should().BeEmpty();
    }

    [Fact]
    public async Task Export_WithoutFingerprint_HasNoFingerprintEntry()
    {
        var loadout = await CreateModdedLoadout();
        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        var exportResult = await new LoadoutExporter(ServiceProvider).Export(loadout, package.Path, new LoadoutExportOptions { IncludeFingerprint = false });

        exportResult.Fingerprint.Should().BeNull();
        (await SetupFingerprintService.ReadFromPackage(package.Path)).Should().BeNull();
        (await ServiceProvider.GetRequiredService<SetupFingerprintService>().CompareWithPackage(loadout, package.Path)).Should().BeNull();
    }

    [Fact]
    public async Task Import_KeepsTheNexusModsLinkOfACollection()
    {
        var (loadout, nexus) = await CreateLoadoutWithNexusCollection();
        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(loadout, package.Path, new LoadoutExportOptions { IncludeFingerprint = false });

        var manifest = await LoadoutImporter.ReadManifest(package.Path);
        var exported = manifest.Collections.Single(c => c.Slug == CollectionSlugValue);
        exported.Link.Should().NotBeNull();
        exported.Link!.Downloads.Select(d => d.Index).Should().Equal(0, 1);

        var result = await new LoadoutImporter(ServiceProvider).Import(package.Path, GameInstallation, new LoadoutImportOptions { Name = "Imported" });

        result.RelinkedCollections.Should().Be(1);
        result.Warnings.Should().NotContain(w => w.Contains(CollectionName));

        var db = Connection.Db;
        var group = FindCollection(result.Loadout, CollectionName);
        var nexusGroup = NexusCollectionLoadoutGroup.Load(db, group.Id);
        nexusGroup.IsValid().Should().BeTrue("the collection keeps its Nexus Mods link");
        nexusGroup.CollectionId.Should().Be(nexus.Collection);
        nexusGroup.RevisionId.Should().Be(nexus.Revision);
        nexusGroup.LibraryFileId.Value.Should().Be(nexus.LibraryFile);
        group.IsReadOnly.Should().BeTrue("it is the same Nexus Mods collection as on the exporting machine");

        var mod = FindItem(result.Loadout, CollectionModName);
        var item = NexusCollectionItemLoadoutGroup.Load(db, mod);
        item.IsValid().Should().BeTrue();
        item.DownloadId.Should().Be(nexus.FirstDownload);
        item.IsRequired.Should().BeTrue();
        item.AsLoadoutItemGroup().AsLoadoutItem().ParentId.Value.Should().Be(group.Id);
    }

    [Fact]
    public async Task Import_WithoutTheCollectionFile_MakesAnEditableLocalCollection()
    {
        var (loadout, nexus) = await CreateLoadoutWithNexusCollection();
        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(loadout, package.Path, new LoadoutExportOptions { IncludeFingerprint = false });

        // This machine knows the revision but doesn't have its collection file.
        using (var tx = Connection.BeginTransaction())
        {
            tx.Delete(nexus.LibraryFile, recursive: false);
            await tx.Commit();
        }

        var result = await new LoadoutImporter(ServiceProvider).Import(package.Path, GameInstallation, new LoadoutImportOptions { Name = "Imported" });

        result.RelinkedCollections.Should().Be(0);
        result.Warnings.Should().Contain(w => w.Contains(CollectionName) && w.Contains("collection file"));

        var db = Connection.Db;
        var group = FindCollection(result.Loadout, CollectionName);
        NexusCollectionLoadoutGroup.Load(db, group.Id).IsValid().Should().BeFalse();
        group.IsReadOnly.Should().BeFalse("an unlinked collection can be edited");

        var mod = FindItem(result.Loadout, CollectionModName);
        NexusCollectionItemLoadoutGroup.Load(db, mod).IsValid().Should().BeFalse();
        LoadoutItem.Load(db, mod).ParentId.Value.Should().Be(group.Id, "the mod stays in its collection");
    }

    [Fact]
    public async Task Import_KeepsTheNexusModsLinkOfModsStoredInTheFile()
    {
        var (loadout, item) = await CreateLoadoutWithNexusMod();
        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(loadout, package.Path, new LoadoutExportOptions { EmbedAllFiles = true, IncludeFingerprint = false });

        // Another machine that knows nothing about the mod
        await RemoveNexusMod(item, removeMetadata: true);
        var result = await new LoadoutImporter(ServiceProvider).Import(package.Path, GameInstallation, new LoadoutImportOptions { Name = "Imported" });

        result.Warnings.Should().NotContain(w => w.Contains("link"));
        var imported = NexusModsLibraryItem.All(Connection.Db).Single();
        imported.FileMetadata.Uid.Should().Be(NexusFile);
        imported.FileMetadata.Name.Should().Be("Nexus file");
        imported.ModPageMetadata.Uid.Should().Be(NexusPage);
        imported.ModPageMetadata.Name.Should().Be("Nexus page");
        imported.FileMetadata.ModPageId.Should().Be(imported.ModPageMetadataId);

        // A machine that knows the mod keeps its own information about it
        await RemoveNexusMod(imported, removeMetadata: false);
        await new LoadoutImporter(ServiceProvider).Import(package.Path, GameInstallation, new LoadoutImportOptions { Name = "Imported again" });

        NexusModsLibraryItem.All(Connection.Db).Single().FileMetadataId.Should().Be(imported.FileMetadataId);
        NexusModsFileMetadata.All(Connection.Db).Should().ContainSingle();
        NexusModsModPageMetadata.All(Connection.Db).Should().ContainSingle();
    }

    [Fact]
    public async Task Import_ReadsFormatVersion3AndWarnsAboutLostLinks()
    {
        var (loadout, item) = await CreateLoadoutWithNexusMod();
        var expected = Describe(loadout);
        var name = item.AsLibraryItem().Name;
        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(loadout, package.Path, new LoadoutExportOptions { EmbedAllFiles = true, IncludeFingerprint = false });

        // Version 3 is the same without the related records. The mod files are still stored on this machine.
        var manifest = JsonNode.Parse(NativePackage.Read(package.Path.ToString()).Manifest)!.AsObject();
        manifest.Remove("relatedRecords").Should().BeTrue();
        manifest["formatVersion"] = 3;
        manifest["blobs"] = new JsonArray();
        await using var older = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        NativePackage.Write(older.Path.ToString(), manifest.ToJsonString(), null, []);

        await RemoveNexusMod(item, removeMetadata: true);
        var result = await new LoadoutImporter(ServiceProvider).Import(older.Path, GameInstallation, new LoadoutImportOptions { Name = "Imported" });

        Describe(result.Loadout).Should().BeEquivalentTo(expected);
        NexusModsLibraryItem.All(Connection.Db).Should().BeEmpty();
        result.Warnings.Should().Contain(w => w.Contains(name) && w.Contains("lost their link"));
    }

    [Fact]
    public async Task Import_KeepsTheLinkOfACollectionSharedFromTheApp()
    {
        _ = InitAndGetSortOrderManager();
        var loadout = await CreateLoadout();
        EntityId user, collection;
        using (var tx = Connection.BeginTransaction())
        {
            user = tx.TempId();
            tx.Add(user, User.Name, "me");
            tx.Add(user, User.NexusId, 42UL);

            collection = tx.TempId();
            tx.Add(collection, CollectionMetadata.CollectionId, CollectionId.From(7));
            tx.Add(collection, CollectionMetadata.Slug, CollectionSlug.From(CollectionSlugValue));
            tx.Add(collection, CollectionMetadata.Name, CollectionName);
            tx.Add(collection, CollectionMetadata.GameId, GameInstallation.Game.NexusModsGameId.Value);
            tx.Add(collection, CollectionMetadata.Author, user);

            var group = tx.TempId();
            tx.Add(group, LoadoutItem.Name, CollectionName);
            tx.Add(group, LoadoutItem.Loadout, loadout.Id);
            tx.Add(group, LoadoutItemGroup.Group, Null.Instance);
            tx.Add(group, CollectionGroup.IsReadOnly, false);
            tx.Add(group, ManagedCollectionLoadoutGroup.Collection, collection);
            tx.Add(group, ManagedCollectionLoadoutGroup.CurrentRevisionNumber, RevisionNumber.From(2));
            tx.Add(group, ManagedCollectionLoadoutGroup.LastUploadDate, DateTimeOffset.UnixEpoch);

            var commit = await tx.Commit();
            (user, collection) = (commit[user], commit[collection]);
        }

        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(loadout.Rebase(), package.Path, new LoadoutExportOptions { IncludeFingerprint = false });

        // Another machine that never saw the collection
        await LoadoutManager.DeleteLoadout(loadout.LoadoutId);
        using (var tx = Connection.BeginTransaction())
        {
            tx.Delete(collection, recursive: false);
            tx.Delete(user, recursive: false);
            await tx.Commit();
        }

        var result = await new LoadoutImporter(ServiceProvider).Import(package.Path, GameInstallation, new LoadoutImportOptions { Name = "Imported" });

        result.Warnings.Should().NotContain(w => w.Contains(CollectionName));
        var shared = ManagedCollectionLoadoutGroup.Load(Connection.Db, FindCollection(result.Loadout, CollectionName).Id);
        shared.IsValid().Should().BeTrue("sharing it again has to add a revision to the same collection");
        shared.CurrentRevisionNumber.Should().Be(RevisionNumber.From(2));
        shared.Collection.CollectionId.Should().Be(CollectionId.From(7));
        shared.Collection.Slug.Should().Be(CollectionSlug.From(CollectionSlugValue));
        shared.Collection.Author.Name.Should().Be("me");
    }

    [Fact]
    public async Task Import_DoesNotMixUpArchivesMadeByTheApp()
    {
        _ = InitAndGetSortOrderManager();
        var loadout = await CreateLoadout();
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, [(RelativePath)"r6/scripts/bundled.reds"], loadout, "Bundled mod");
            await tx.Commit();
        }

        var mod = FindItem(loadout.Rebase(), "Bundled mod");
        var file = LoadoutItem.FindByLoadout(Connection.Db, loadout).OfTypeLoadoutItemWithTargetPath().OfTypeLoadoutFile().Single(x => x.AsLoadoutItemWithTargetPath().AsLoadoutItem().ParentId.Value == mod);
        var archive = await AddBundledFilesArchive("Bundled Files - this one", file.Hash, file.Size);
        var other = await AddBundledFilesArchive("Bundled Files - another one", file.Hash, file.Size);
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(mod, LibraryLinkedLoadoutItem.LibraryItemId, LibraryItemId.From(archive));
            await tx.Commit();
        }

        await using var package = TemporaryFileManager.CreateFile(new Extension(LoadoutPackage.Extension));
        await new LoadoutExporter(ServiceProvider).Export(loadout.Rebase(), package.Path, new LoadoutExportOptions { IncludeFingerprint = false });

        // Another machine that has only the other archive
        await LoadoutManager.DeleteLoadout(loadout.LoadoutId);
        await LibraryService.RemoveLibraryItems([LibraryItem.Load(Connection.Db, archive)], GarbageCollectorRunMode.DoNotRun);

        var result = await new LoadoutImporter(ServiceProvider).Import(package.Path, GameInstallation, new LoadoutImportOptions { Name = "Imported" });

        var linked = LibraryLinkedLoadoutItem.Load(Connection.Db, FindItem(result.Loadout, "Bundled mod")).LibraryItem;
        linked.Id.Should().NotBe(other);
        linked.Name.Should().Be("Bundled Files - this one");
        ManuallyCreatedArchive.All(Connection.Db).Should().HaveCount(2);
    }

    private async Task<EntityId> AddBundledFilesArchive(string name, Hash fileHash, Size fileSize)
    {
        using var tx = Connection.BeginTransaction();
        var archive = tx.TempId();
        tx.Add(archive, LibraryItem.Name, name);
        tx.Add(archive, LibraryFile.FileName, (RelativePath)name);
        tx.Add(archive, LibraryFile.Hash, Hash.Zero);
        tx.Add(archive, LibraryFile.Size, fileSize);
        tx.Add(archive, LibraryArchive.Archive, Null.Instance);
        tx.Add(archive, ManuallyCreatedArchive.Source, ManuallyCreatedArchive.CreationSource.CollectionBundled);

        var file = tx.TempId();
        tx.Add(file, LibraryItem.Name, "file");
        tx.Add(file, LibraryFile.FileName, (RelativePath)"file");
        tx.Add(file, LibraryFile.Hash, fileHash);
        tx.Add(file, LibraryFile.Size, fileSize);
        tx.Add(file, LibraryArchiveFileEntry.Path, (RelativePath)"file");
        tx.Add(file, LibraryArchiveFileEntry.Parent, archive);

        return (await tx.Commit())[archive];
    }

    private FileUid NexusFile => new(FileId.From(5678), GameInstallation.Game.NexusModsGameId.Value);
    private ModUid NexusPage => new(ModId.From(1234), GameInstallation.Game.NexusModsGameId.Value);

    /// <summary>
    /// A loadout where one of the mods was downloaded from Nexus Mods.
    /// </summary>
    private async Task<(Loadout.ReadOnly Loadout, NexusModsLibraryItem.ReadOnly Item)> CreateLoadoutWithNexusMod()
    {
        var loadout = await CreateModdedLoadout();
        var item = LibraryLinkedLoadoutItem.All(Connection.Db)
            .First(x => x.AsLoadoutItemGroup().AsLoadoutItem().LoadoutId == loadout.LoadoutId)
            .LibraryItem;

        using var tx = Connection.BeginTransaction();
        var page = new NexusModsModPageMetadata.New(tx)
        {
            Uid = NexusPage,
            Name = "Nexus page",
            GameDomain = GameDomain.From("cyberpunk2077"),
            UpdatedAt = DateTimeOffset.UnixEpoch,
            DataUpdatedAt = DateTimeOffset.UnixEpoch,
        };
        var file = new NexusModsFileMetadata.New(tx)
        {
            Uid = NexusFile,
            Name = "Nexus file",
            Version = "1.0",
            UploadedAt = DateTimeOffset.UnixEpoch,
            ModPageId = page,
        };
        tx.Add(item.Id, NexusModsLibraryItem.FileMetadata, file.Id);
        tx.Add(item.Id, NexusModsLibraryItem.ModPageMetadata, page.Id);
        await tx.Commit();

        return (loadout.Rebase(), NexusModsLibraryItem.Load(Connection.Db, item.Id));
    }

    /// <summary>
    /// Removes every loadout and the mod from the library, but not the stored files.
    /// </summary>
    private async Task RemoveNexusMod(NexusModsLibraryItem.ReadOnly item, bool removeMetadata)
    {
        foreach (var loadout in Loadout.All(Connection.Db).ToArray())
            await LoadoutManager.DeleteLoadout(loadout.LoadoutId);

        await LibraryService.RemoveLibraryItems([item.AsLibraryItem()], GarbageCollectorRunMode.DoNotRun);
        if (!removeMetadata) return;

        using var tx = Connection.BeginTransaction();
        tx.Delete(item.FileMetadataId, recursive: false);
        tx.Delete(item.ModPageMetadataId, recursive: false);
        await tx.Commit();
    }

    private const string CollectionName = "Night City Essentials";
    private const string CollectionSlugValue = "abc123";
    private const string CollectionModName = "Collection mod";

    private record NexusCollectionIds(CollectionMetadataId Collection, CollectionRevisionMetadataId Revision, EntityId LibraryFile, CollectionDownloadId FirstDownload);

    /// <summary>
    /// A loadout with a Nexus Mods collection (revision 3, two mods listed) that has one installed mod.
    /// </summary>
    private async Task<(Loadout.ReadOnly Loadout, NexusCollectionIds Ids)> CreateLoadoutWithNexusCollection()
    {
        _ = InitAndGetSortOrderManager();
        var loadout = await CreateLoadout();

        EntityId collection, revision, libraryFile, download0, group;
        using (var tx = Connection.BeginTransaction())
        {
            var user = tx.TempId();
            tx.Add(user, User.Name, "curator");
            tx.Add(user, User.NexusId, 42UL);

            collection = tx.TempId();
            tx.Add(collection, CollectionMetadata.CollectionId, CollectionId.From(7));
            tx.Add(collection, CollectionMetadata.Slug, CollectionSlug.From(CollectionSlugValue));
            tx.Add(collection, CollectionMetadata.Name, CollectionName);
            tx.Add(collection, CollectionMetadata.GameId, GameInstallation.Game.NexusModsGameId.Value);
            tx.Add(collection, CollectionMetadata.Author, user);

            revision = tx.TempId();
            tx.Add(revision, CollectionRevisionMetadata.RevisionId, RevisionId.From(70));
            tx.Add(revision, CollectionRevisionMetadata.RevisionNumber, RevisionNumber.From(3));
            tx.Add(revision, CollectionRevisionMetadata.Collection, collection);

            download0 = tx.TempId();
            var download1 = tx.TempId();
            foreach (var (download, index) in new[] { (download0, 0), (download1, 1) })
            {
                tx.Add(download, CollectionDownload.CollectionRevision, revision);
                tx.Add(download, CollectionDownload.Name, $"Download {index}");
                tx.Add(download, CollectionDownload.IsOptional, false);
                tx.Add(download, CollectionDownload.ArrayIndex, index);
            }

            libraryFile = tx.TempId();
            tx.Add(libraryFile, LibraryItem.Name, "collection archive");
            tx.Add(libraryFile, NexusModsCollectionLibraryFile.CollectionSlug, CollectionSlug.From(CollectionSlugValue));
            tx.Add(libraryFile, NexusModsCollectionLibraryFile.CollectionRevisionNumber, RevisionNumber.From(3));

            group = tx.TempId();
            tx.Add(group, LoadoutItem.Name, CollectionName);
            tx.Add(group, LoadoutItem.Loadout, loadout.Id);
            tx.Add(group, LoadoutItemGroup.Group, Null.Instance);
            tx.Add(group, CollectionGroup.IsReadOnly, true);
            tx.Add(group, NexusCollectionLoadoutGroup.Collection, collection);
            tx.Add(group, NexusCollectionLoadoutGroup.Revision, revision);
            tx.Add(group, NexusCollectionLoadoutGroup.LibraryFile, libraryFile);

            var result = await tx.Commit();
            (collection, revision, libraryFile, download0, group) = (result[collection], result[revision], result[libraryFile], result[download0], result[group]);
        }

        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, [(RelativePath)"archive/pc/mod/collection_mod.archive"], loadout, CollectionModName, parentGroup: LoadoutItemGroupId.From(group));
            await tx.Commit();
        }

        var mod = FindItem(loadout.Rebase(), CollectionModName);
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(mod, NexusCollectionItemLoadoutGroup.IsRequired, true);
            tx.Add(mod, NexusCollectionItemLoadoutGroup.Download, download0);
            await tx.Commit();
        }

        loadout = await Synchronizer.Synchronize(loadout.Rebase());
        NexusCollectionLoadoutGroup.Load(Connection.Db, group).IsValid().Should().BeTrue("the test needs a Nexus Mods collection");

        return (loadout.Rebase(), new NexusCollectionIds(
            CollectionMetadataId.From(collection),
            CollectionRevisionMetadataId.From(revision),
            libraryFile,
            CollectionDownloadId.From(download0)));
    }

    private static CollectionGroup.ReadOnly FindCollection(Loadout.ReadOnly loadout, string name)
    {
        return CollectionGroup.All(loadout.Db)
            .Single(x => x.AsLoadoutItemGroup().AsLoadoutItem().LoadoutId == loadout.LoadoutId && x.AsLoadoutItemGroup().AsLoadoutItem().Name == name);
    }

    private static EntityId FindItem(Loadout.ReadOnly loadout, string name)
    {
        return LoadoutItem.FindByLoadout(loadout.Db, loadout).Single(x => x.Name == name).Id;
    }

    /// <summary>
    /// A loadout with two REDmod archives (so it has a load order), one disabled mod and one hand-made mod.
    /// </summary>
    private async Task<Loadout.ReadOnly> CreateModdedLoadout()
    {
        _ = InitAndGetSortOrderManager();
        var loadout = await CreateLoadout();

        await using var tempDir = TemporaryFileManager.CreateFolder();
        foreach (var file in RedModArchives)
        {
            var sourcePath = FileSystem.GetKnownPath(KnownPath.EntryDirectory).Combine("Resources/" + file);
            var copyPath = tempDir.Path.Combine(file);
            File.Copy(sourcePath.ToString(), copyPath.ToString(), overwrite: true);

            var libraryArchive = await RegisterLocalArchive(copyPath);
            await LoadoutManager.InstallItem(libraryArchive.AsLibraryFile().AsLibraryItem(), loadout);
        }

        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, [(RelativePath)"bin/x64/plugins/cyber_engine_tweaks/mods/my_tweak/init.lua"], loadout, "My tweaks");
            await tx.Commit();
        }

        // Disable the first REDmod.
        var firstMod = LibraryLinkedLoadoutItem.All(Connection.Db)
            .First(x => x.AsLoadoutItemGroup().AsLoadoutItem().LoadoutId == loadout.LoadoutId);
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(firstMod.Id, LoadoutItem.Disabled, Null.Instance);
            await tx.Commit();
        }

        loadout = await Synchronizer.Synchronize(loadout.Rebase());

        // Bring the load orders up to date, then move one REDmod so the order isn't the default one.
        var sortOrderManager = InitAndGetSortOrderManager();
        await sortOrderManager.UpdateLoadOrders(loadout.LoadoutId);

        // Each collection has its own load order, which the manager also fills in the background. Bring those up
        // to date too, or the export can catch one half-filled and the import fills in the rest.
        foreach (var collection in CollectionGroup.All(Connection.Db).Where(x => x.AsLoadoutItemGroup().AsLoadoutItem().LoadoutId == loadout.LoadoutId))
            await sortOrderManager.UpdateLoadOrders(loadout.LoadoutId, collection.CollectionGroupId);

        var variety = ServiceProvider.GetRequiredService<RedModSortOrderVariety>();
        var sortOrderId = variety.GetSortOrderIdFor(OneOf<LoadoutId, CollectionGroupId>.FromT0(loadout.LoadoutId)).Value;
        var items = variety.GetSortOrderItems(sortOrderId, Connection.Db).OrderBy(x => x.SortIndex).ToArray();
        items.Should().HaveCountGreaterThan(2, "the test needs a load order to compare");
        var second = items[1].Key;

        // The load order manager keeps updating in the background, which can make a move fail; retry.
        for (var attempt = 0; attempt < 20 && FirstInLoadOrder() != second.Key; attempt++)
        {
            await variety.MoveItemDelta(sortOrderId, second, -1);
            await Task.Delay(100);
        }

        FirstInLoadOrder().Should().Be(second.Key);

        return loadout.Rebase();
    }

    private string FirstInLoadOrder()
    {
        var variety = ServiceProvider.GetRequiredService<RedModSortOrderVariety>();
        var db = Connection.Db;
        var loadout = Loadout.All(db).Last();
        var sortOrderId = variety.GetSortOrderIdFor(OneOf<LoadoutId, CollectionGroupId>.FromT0(loadout.LoadoutId), db).Value;
        return variety.GetSortOrderItems(sortOrderId, db).OrderBy(x => x.SortIndex).First().Key.Key;
    }

    private record FileDescription(string Mod, bool ModDisabled, string Path, Hash Hash, Size Size);

    private static FileDescription[] Describe(Loadout.ReadOnly loadout)
    {
        return LoadoutItem.FindByLoadout(loadout.Db, loadout)
            .Select(item => LoadoutFile.Load(loadout.Db, item.Id))
            .Where(file => file.IsValid())
            .Select(file =>
            {
                var item = file.AsLoadoutItemWithTargetPath().AsLoadoutItem();
                var parent = item.Parent.AsLoadoutItem();
                var path = file.AsLoadoutItemWithTargetPath().TargetPath;
                return new FileDescription(parent.Name, parent.IsDisabled, $"{path.Item2}/{path.Item3}", file.Hash, file.Size);
            })
            .OrderBy(x => x.Path, StringComparer.Ordinal)
            .ThenBy(x => x.Mod, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] DescribeLoadOrder(Loadout.ReadOnly loadout)
    {
        // A loadout has one load order for itself and one for each collection in it.
        var db = loadout.Db;
        var result = new List<string>();
        foreach (var sortOrder in SortOrder.FindByLoadout(db, loadout).OrderBy(x => x.SortOrderTypeId))
        {
            var owner = sortOrder.ParentEntity.Match(
                loadoutId =>
                {
                    loadoutId.Should().Be(loadout.LoadoutId, "the load order belongs to the loadout");
                    return "loadout";
                },
                collectionId =>
                {
                    var collection = CollectionGroup.Load(db, collectionId);
                    collection.IsValid().Should().BeTrue("the load order belongs to a collection of this loadout");
                    collection.AsLoadoutItemGroup().AsLoadoutItem().LoadoutId.Should().Be(loadout.LoadoutId);
                    return "collection " + collection.AsLoadoutItemGroup().AsLoadoutItem().Name;
                });

            var items = SortOrderItem.FindByParentSortOrder(db, sortOrder)
                .OrderBy(x => x.SortIndex)
                .Select(x => string.Join(";", db.Get(x.Id).Resolved(db.Connection)
                    .Select(d => d.ToString()!.Trim('(', ')').Split(", "))
                    .Where(parts => parts[2] != "ParentSortOrder")
                    .Select(parts => parts[2] + "=" + parts[3])
                    .Order()));

            result.Add($"{owner}: {string.Join(" | ", items)}");
        }

        result.Should().NotBeEmpty();
        return result.Order().ToArray();
    }

    private static int CountPriorities(Loadout.ReadOnly loadout) => LoadoutItemGroupPriority.FindByLoadout(loadout.Db, loadout).Count;
}
