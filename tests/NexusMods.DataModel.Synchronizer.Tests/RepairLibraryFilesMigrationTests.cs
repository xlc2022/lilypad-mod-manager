using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.DataModel.SchemaVersions;
using NexusMods.DataModel.SchemaVersions.Migrations;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.Paths;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.NexusModsApi;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// Migration 2 repairs what older versions stored about library files: random names of downloads from Nexus Mods,
/// quotation marks around names from other sites, and two sizes for archives made from bundled mods.
/// </summary>
public class RepairLibraryFilesMigrationTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<RepairLibraryFilesMigrationTests>(helper)
{
    private const string RandomName = "618c5a88-0a4c-4b0f-9b51-3f0c6a5c2f11.tmp";

    private async Task RunMigration()
    {
        var migration = ServiceProvider.GetRequiredService<_0002_RepairLibraryFiles>();
        await migration.Prepare(Connection.Db);
        using var tx = Connection.BeginTransaction();
        migration.Migrate(tx, Connection.Db);
        await tx.Commit();
    }

    private static EntityId AddFile(ITransaction tx, string fileName, string itemName)
    {
        var id = tx.TempId();
        tx.Add(id, LibraryItem.Name, itemName);
        tx.Add(id, LibraryFile.FileName, RelativePath.FromUnsanitizedInput(fileName));
        tx.Add(id, LibraryFile.Hash, Hash.From(1));
        tx.Add(id, LibraryFile.Size, Size.From(10));
        return id;
    }

    [Theory]
    [InlineData(RandomName, "Nice Script Mod", "1.0", "Nice Script Mod-1234-1-0-1664414660.tmp")]
    [InlineData("618c5a88-0a4c-4b0f-9b51-3f0c6a5c2f11", "Nice Script Mod", "v2", "Nice Script Mod-1234-v2-1664414660")]
    // Already the real name
    [InlineData("Real-1234-1-0-1664414660.zip", "Nice Script Mod", "1.0", "Real-1234-1-0-1664414660.zip")]
    // It isn't known how Nexus Mods writes these in a file name
    [InlineData(RandomName, "What? A Mod", "1.0", RandomName)]
    [InlineData(RandomName, "Nice Script Mod", "1.0 beta-2", RandomName)]
    public async Task RandomNamesOfNexusModsDownloadsAreReplaced(string stored, string name, string version, string expected)
    {
        EntityId id;
        using (var tx = Connection.BeginTransaction())
        {
            var gameId = GameInstallation.Game.NexusModsGameId.Value;
            var page = new NexusModsModPageMetadata.New(tx)
            {
                Uid = new ModUid(ModId.From(1234), gameId),
                Name = "Page name",
                GameDomain = GameDomain.From("cyberpunk2077"),
                UpdatedAt = DateTimeOffset.UnixEpoch,
                DataUpdatedAt = DateTimeOffset.UnixEpoch,
            };
            var file = new NexusModsFileMetadata.New(tx)
            {
                Uid = new FileUid(FileId.From(5678), gameId),
                Name = name,
                Version = version,
                UploadedAt = DateTimeOffset.FromUnixTimeSeconds(1664414660),
                ModPageId = page,
            };

            id = AddFile(tx, stored, name);
            tx.Add(id, NexusModsLibraryItem.FileMetadata, file.Id);
            tx.Add(id, NexusModsLibraryItem.ModPageMetadata, page.Id);
            id = (await tx.Commit())[id];
        }

        await RunMigration();

        var migrated = LibraryFile.Load(Connection.Db, id);
        migrated.FileName.ToString().Should().Be(expected);
        migrated.AsLibraryItem().Name.Should().Be(name);
    }

    [Fact]
    public async Task QuotesAroundNamesFromOtherSitesAreRemoved()
    {
        EntityId id;
        using (var tx = Connection.BeginTransaction())
        {
            id = AddFile(tx, "\"Some Mod.zip\"", "\"Some Mod.zip\"");
            tx.Add(id, LocalFile.OriginalPath, "\"Some Mod.zip\"");
            tx.Add(id, DirectDownloadLibraryFile.LogicalFileName, "Some mod");
            id = (await tx.Commit())[id];
        }

        await RunMigration();

        var migrated = LibraryFile.Load(Connection.Db, id);
        migrated.FileName.ToString().Should().Be("Some Mod.zip");
        migrated.AsLibraryItem().Name.Should().Be("Some Mod.zip");
    }

    [Fact]
    public async Task ArchivesWithTwoSizesKeepTheRightOne()
    {
        EntityId id;
        using (var tx = Connection.BeginTransaction())
        {
            id = AddFile(tx, "Bundled Files - Mod", "Bundled Files - Mod");
            tx.Add(id, LibraryFile.Size, Size.Zero);
            tx.Add(id, LibraryArchive.Archive, Null.Instance);
            tx.Add(id, ManuallyCreatedArchive.Source, ManuallyCreatedArchive.CreationSource.CollectionBundled);
            id = (await tx.Commit())[id];
        }

        ulong[] Sizes() => Connection.Db.Get(id)
            .Where(x => x.A == Connection.Db.AttributeCache.GetAttributeId(LibraryFile.Size.Id))
            .Select(x => BitConverter.ToUInt64(x.ValueSpan))
            .ToArray();

        Sizes().Should().BeEquivalentTo([0UL, 10UL], "older versions stored both");

        await RunMigration();

        Sizes().Should().Equal(10UL);
    }

    [Fact]
    public void TheMigrationIsRegistered()
    {
        ServiceProvider.GetServices<MigrationDefinition>()
            .Should().Contain(m => m.Type == typeof(_0002_RepairLibraryFiles) && m.Id.Value == 2);
    }
}
