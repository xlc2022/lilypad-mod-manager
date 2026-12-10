using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.NexusModsApi;

namespace NexusMods.DataModel.SchemaVersions.Tests;

public class DuplicateNexusMetadataMigrationTests
{
    [Fact]
    public async Task MigrationMergesMetadataWithoutDeletingAnyLibraryItems()
    {
        var services = new ServiceCollection();
        new Startup().ConfigureServices(services);
        await using var provider = services.BuildServiceProvider();
        var connection = provider.GetRequiredService<IConnection>();
        var migrations = provider.GetRequiredService<MigrationService>();
        var game = NexusModsGameId.From(3333);
        var modUid = new ModUid(ModId.From(42), game);
        var firstFileUid = new FileUid(FileId.From(1), game);
        var secondFileUid = new FileUid(FileId.From(2), game);
        EntityId firstLibraryItem;
        EntityId secondLibraryItem;
        EntityId thirdLibraryItem;

        using (var tx = connection.BeginTransaction())
        {
            var firstPage = AddPage(tx, modUid);
            var duplicatePage = AddPage(tx, modUid);
            var firstFile = AddFile(tx, firstFileUid, firstPage);
            var duplicateFile = AddFile(tx, firstFileUid, duplicatePage);
            var secondFile = AddFile(tx, secondFileUid, duplicatePage);
            var first = AddLibraryItem(tx, firstFile, firstPage);
            var second = AddLibraryItem(tx, duplicateFile, duplicatePage);
            var third = AddLibraryItem(tx, secondFile, duplicatePage);
            var result = await tx.Commit();
            firstLibraryItem = result[first];
            secondLibraryItem = result[second];
            thirdLibraryItem = result[third];
        }

        Assert.Equal(2, NexusModsModPageMetadata.FindByUid(connection.Db, modUid).Count);
        Assert.Equal(2, NexusModsFileMetadata.FindByUid(connection.Db, firstFileUid).Count);

        await migrations.MigrateAll();
        await migrations.MigrateAll();

        var db = connection.Db;
        var page = Assert.Single(NexusModsModPageMetadata.FindByUid(db, modUid));
        var file1 = Assert.Single(NexusModsFileMetadata.FindByUid(db, firstFileUid));
        var file2 = Assert.Single(NexusModsFileMetadata.FindByUid(db, secondFileUid));

        Assert.Equal(page.Id, file1.ModPage.Id);
        Assert.Equal(page.Id, file2.ModPage.Id);
        AssertLibraryItem(firstLibraryItem, file1.Id);
        AssertLibraryItem(secondLibraryItem, file1.Id);
        AssertLibraryItem(thirdLibraryItem, file2.Id);

        void AssertLibraryItem(EntityId id, EntityId file)
        {
            var item = NexusModsLibraryItem.Load(db, id);
            Assert.True(item.IsValid());
            Assert.Equal(page.Id, item.ModPageMetadata.Id);
            Assert.Equal(file, item.FileMetadata.Id);
        }
    }

    private static EntityId AddPage(ITransaction tx, ModUid uid)
    {
        var id = tx.TempId();
        tx.Add(id, NexusModsModPageMetadata.Uid, uid);
        tx.Add(id, NexusModsModPageMetadata.Name, "One mod with two files");
        tx.Add(id, NexusModsModPageMetadata.GameDomain, GameDomain.From("cyberpunk2077"));
        tx.Add(id, NexusModsModPageMetadata.UpdatedAt, DateTime.UnixEpoch);
        tx.Add(id, NexusModsModPageMetadata.DataUpdatedAt, DateTime.UnixEpoch);
        return id;
    }

    private static EntityId AddFile(ITransaction tx, FileUid uid, EntityId page)
    {
        var id = tx.TempId();
        tx.Add(id, NexusModsFileMetadata.Uid, uid);
        tx.Add(id, NexusModsFileMetadata.Name, "Mod file");
        tx.Add(id, NexusModsFileMetadata.Version, "1.0");
        tx.Add(id, NexusModsFileMetadata.UploadedAt, DateTime.UnixEpoch);
        tx.Add(id, NexusModsFileMetadata.ModPageId, page);
        return id;
    }

    private static EntityId AddLibraryItem(ITransaction tx, EntityId file, EntityId page)
    {
        var id = tx.TempId();
        tx.Add(id, LibraryItem.Name, "Mod archive");
        tx.Add(id, NexusModsLibraryItem.FileMetadataId, file);
        tx.Add(id, NexusModsLibraryItem.ModPageMetadataId, page);
        return id;
    }
}
