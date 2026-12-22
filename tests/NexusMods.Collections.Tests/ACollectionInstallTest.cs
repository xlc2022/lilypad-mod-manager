using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Collections;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusModsLibrary.Models;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Games.TestFramework;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Networking.NexusWebApi;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Hashes;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;

namespace NexusMods.Collections.Tests;

/// <summary>
/// Base class for tests that install a collection made by the test. Every mod of it is a download from another site
/// that is already in the library, so nothing is downloaded.
/// </summary>
public abstract class ACollectionInstallTest<TTest, TGame>(ITestOutputHelper helper) : AIsolatedGameTest<TTest, TGame>(helper)
    where TGame : IGame
{
    protected const string CollectionName = "Test collection";

    /// <param name="Files">Path in the archive and text of every file. Mods with the same files share an archive.</param>
    /// <param name="Targets">Where to put which file (path in the archive), or null to leave it to the installers.</param>
    /// <param name="Patches">Path in the archive and new text of the files that the collection changes.</param>
    protected record TestMod(
        Dictionary<string, string> Files,
        Dictionary<string, string>? Targets = null,
        Dictionary<string, string>? Patches = null,
        bool Optional = false);

    /// <summary>
    /// A mod with one file, which is placed at <paramref name="target"/>.
    /// </summary>
    protected static TestMod OneFile(string text, string target, bool optional = false)
    {
        return new TestMod(new Dictionary<string, string> { ["file.txt"] = text }, new Dictionary<string, string> { [target] = "file.txt" }, Optional: optional);
    }

    protected record TestCollection(NexusModsCollectionLibraryFile.ReadOnly Source, CollectionRevisionMetadata.ReadOnly Revision, string[] Md5s);

    protected static string TagOf(int index) => $"tag{index}";

    protected static object RuleByTag(string type, int source, int other) => new
    {
        type,
        source = new { tag = TagOf(source) },
        reference = new { tag = TagOf(other) },
    };

    protected async Task<TestCollection> AddCollection(TestMod[] mods, Func<string[], object[]>? rules = null)
    {
        await using var folder = TemporaryFileManager.CreateFolder();

        var archives = new Dictionary<string, string>();
        var md5s = new string[mods.Length];
        for (var i = 0; i < mods.Length; i++)
        {
            var contents = JsonSerializer.Serialize(mods[i].Files);
            if (!archives.TryGetValue(contents, out var md5))
            {
                var path = await WriteZip(folder.Path.Combine($"mod{i}.zip"), mods[i].Files.ToDictionary(x => x.Key, x => Encoding.UTF8.GetBytes(x.Value)));
                md5 = Convert.ToHexString(MD5.HashData(await path.ReadAllBytesAsync())).ToLowerInvariant();
                archives[contents] = md5;

                var archive = await RegisterLocalArchive(path);
                using var tx = Connection.BeginTransaction();
                tx.Add(archive.Id, LibraryFile.Md5, Md5Value.FromHex(md5));
                tx.Add(archive.Id, DirectDownloadLibraryFile.LogicalFileName, $"mod{i}.zip");
                await tx.Commit();
            }

            md5s[i] = md5;
        }

        var json = JsonSerializer.Serialize(new
        {
            info = new { name = CollectionName, domainName = "cyberpunk2077" },
            mods = mods.Select((mod, i) => new
            {
                name = $"Mod {i}",
                version = "1",
                optional = mod.Optional,
                domainName = "cyberpunk2077",
                source = new { type = "direct", url = $"https://example.com/{i}", md5 = md5s[i], fileSize = 1, tag = TagOf(i), logicalFilename = $"Mod {i}" },
                hashes = (mod.Targets ?? []).Select(x => new { path = x.Key, md5 = Md5(mod.Files[x.Value]) }),
                patches = (mod.Patches ?? []).ToDictionary(x => x.Key, x => Crc32(mod.Files[x.Key])),
            }),
            modRules = rules?.Invoke(md5s) ?? [],
        });

        var collectionFiles = new Dictionary<string, byte[]> { ["collection.json"] = Encoding.UTF8.GetBytes(json) };
        for (var i = 0; i < mods.Length; i++)
        {
            foreach (var (path, text) in mods[i].Patches ?? [])
            {
                using var patch = new MemoryStream();
                BsDiff.BinaryPatch.Create(Encoding.UTF8.GetBytes(mods[i].Files[path]), Encoding.UTF8.GetBytes(text), patch);
                collectionFiles[$"patches/Mod {i}/{path}.diff"] = patch.ToArray();
            }
        }

        var collectionArchive = await RegisterLocalArchive(await WriteZip(folder.Path.Combine("collection.zip"), collectionFiles));
        var revision = await AddRevision(collectionArchive, mods, md5s);

        var source = NexusModsCollectionLibraryFile.Load(Connection.Db, collectionArchive.Id);
        var root = await NexusModsLibrary.ParseCollectionJsonFile(source, CancellationToken.None);
        using (var tx = Connection.BeginTransaction())
        {
            NexusModsLibrary.AddCollectionDownloadRules(tx, root, revision);
            await tx.Commit();
        }

        return new TestCollection(source, revision.Rebase(Connection.Db), md5s);
    }

    private async Task<CollectionRevisionMetadata.ReadOnly> AddRevision(LibraryArchive.ReadOnly collectionArchive, TestMod[] mods, string[] md5s)
    {
        using var tx = Connection.BeginTransaction();
        tx.Add(collectionArchive.Id, NexusModsCollectionLibraryFile.CollectionSlug, CollectionSlug.From("abc"));
        tx.Add(collectionArchive.Id, NexusModsCollectionLibraryFile.CollectionRevisionNumber, RevisionNumber.From(3));

        var user = tx.TempId();
        tx.Add(user, User.Name, "curator");
        tx.Add(user, User.NexusId, 42UL);

        var collection = tx.TempId();
        tx.Add(collection, CollectionMetadata.CollectionId, CollectionId.From(7));
        tx.Add(collection, CollectionMetadata.Slug, CollectionSlug.From("abc"));
        tx.Add(collection, CollectionMetadata.Name, CollectionName);
        tx.Add(collection, CollectionMetadata.GameId, GameInstallation.Game.NexusModsGameId.Value);
        tx.Add(collection, CollectionMetadata.Author, user);

        var revision = tx.TempId();
        tx.Add(revision, CollectionRevisionMetadata.RevisionId, RevisionId.From(70));
        tx.Add(revision, CollectionRevisionMetadata.RevisionNumber, RevisionNumber.From(3));
        tx.Add(revision, CollectionRevisionMetadata.Collection, collection);

        for (var i = 0; i < mods.Length; i++)
        {
            var download = tx.TempId();
            tx.Add(download, CollectionDownload.CollectionRevision, revision);
            tx.Add(download, CollectionDownload.Name, $"Mod {i}");
            tx.Add(download, CollectionDownload.IsOptional, mods[i].Optional);
            tx.Add(download, CollectionDownload.ArrayIndex, i);
            tx.Add(download, CollectionDownloadExternal.Md5, Md5Value.FromHex(md5s[i]));
            tx.Add(download, CollectionDownloadExternal.Size, Size.From(1));
            tx.Add(download, CollectionDownloadExternal.Uri, new Uri($"https://example.com/{i}"));
        }

        var result = await tx.Commit();
        return CollectionRevisionMetadata.Load(result.Db, result[revision]);
    }

    /// <summary>
    /// Installs the mods with these indexes, or every mod that isn't optional.
    /// </summary>
    protected async Task<InstallCollectionJob> Install(TestCollection collection, LoadoutId loadout, params int[] indexes)
    {
        var items = collection.Revision.Downloads
            .Where(x => indexes.Length == 0 ? !x.IsOptional : indexes.Contains(x.ArrayIndex))
            .ToArray();
        var job = InstallCollectionJob.Create(ServiceProvider, loadout, collection.Source, collection.Revision, items);
        await job;
        return job.JobDefinition;
    }

    protected LoadoutItem.ReadOnly CollectionIn(LoadoutId loadout)
    {
        return NexusCollectionLoadoutGroup.All(Connection.Db)
            .Select(x => x.AsCollectionGroup().AsLoadoutItemGroup().AsLoadoutItem())
            .Single(x => x.LoadoutId == loadout);
    }

    /// <summary>
    /// Text of every file that the loadout puts in the game folder.
    /// </summary>
    protected async Task<Dictionary<GamePath, string>> InstalledFiles(LoadoutId loadout)
    {
        var result = new Dictionary<GamePath, string>();
        foreach (var file in LoadoutItem.FindByLoadout(Connection.Db, loadout).OfTypeLoadoutItemWithTargetPath().OfTypeLoadoutFile())
        {
            await using var stream = await FileStore.GetFileStream(file.Hash);
            using var reader = new StreamReader(stream);
            result[file.AsLoadoutItemWithTargetPath().TargetPath] = await reader.ReadToEndAsync();
        }

        return result;
    }

    private static async Task<AbsolutePath> WriteZip(AbsolutePath path, Dictionary<string, byte[]> files)
    {
        await using var stream = path.Create();
        await using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, bytes) in files)
        {
            await using var entry = await zip.CreateEntry(name).OpenAsync();
            await entry.WriteAsync(bytes);
        }

        return path;
    }

    private static string Md5(string text) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    private static string Crc32(string text) => System.IO.Hashing.Crc32.HashToUInt32(Encoding.UTF8.GetBytes(text)).ToString("X8");
}
