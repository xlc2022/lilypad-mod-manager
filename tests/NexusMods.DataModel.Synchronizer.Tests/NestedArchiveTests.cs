using System.IO.Compression;
using FluentAssertions;
using NexusMods.Abstractions.GC;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// A mod can install an archive that is inside its own archive.
/// </summary>
public class NestedArchiveTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<NestedArchiveTests>(helper)
{
    private static byte[] Zip(params (string Name, byte[] Contents)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, contents) in files)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(contents);
            }
        }

        return stream.ToArray();
    }

    [Fact]
    public async Task AnArchiveInsideAModReachesTheGameFolder()
    {
        var inner = Zip(("inner.txt", "inner"u8.ToArray()));
        await using var folder = TemporaryFileManager.CreateFolder();
        var path = folder.Path.Combine("mod.zip");
        await path.WriteAllBytesAsync(Zip(("tools/readme.txt", "text"u8.ToArray()), ("tools/optional.zip", inner)));

        var archive = await RegisterLocalArchive(path);
        await ServiceProvider.GetRequiredService<IGarbageCollectorRunner>().RunAsync();

        var loadout = await CreateLoadout();
        await LoadoutManager.InstallItem(archive.AsLibraryFile().AsLibraryItem(), loadout);
        await Synchronizer.Synchronize(loadout.Rebase());

        var installed = GameInstallation.Locations.ToAbsolutePath(new GamePath(LocationId.Game, "tools/optional.zip"));
        installed.FileExists.Should().BeTrue();
        (await installed.ReadAllBytesAsync()).Should().Equal(inner);
    }
}
