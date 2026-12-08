using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.RedEngine.ModInstallers;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Sdk.Library;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.Games.RedEngine.Tests.LibraryArchiveInstallerTests;

/// <summary>
/// The installer places files with the Rust port of Vortex's Cyberpunk installers. The port itself is tested against
/// V2077's own examples in <c>native/lilypad_core</c>; these tests check that the installer hands the planner the
/// right input (file list, archive name, file contents) and records its result in the loadout.
/// </summary>
public class CyberpunkLayoutInstallerTests(ITestOutputHelper outputHelper) : ALibraryArchiveInstallerTests<CyberpunkLayoutInstallerTests, Cyberpunk2077Game>(outputHelper)
{
    private const string NexusArchiveName = "Cool Mod-1234-1-0-1700000000.zip";

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddRedEngineGames()
            .AddUniversalGameLocator<Cyberpunk2077Game>(new Version("1.6.1"));
    }

    [Fact]
    public async Task FilesInGameFoldersKeepTheirPaths()
    {
        var placed = await InstallFiles(NexusArchiveName, Files("archive/pc/mod/cool.archive", "r6/scripts/cool/cool.reds"));

        placed.Should().BeEquivalentTo(
            "archive/pc/mod/cool.archive",
            "r6/scripts/cool/cool.reds"
        );
    }

    [Fact]
    public async Task AWrappingFolderIsRemoved()
    {
        var placed = await InstallFiles(NexusArchiveName, Files("Cool Mod/archive/pc/mod/cool.archive", "Cool Mod/bin/x64/plugins/cyber_engine_tweaks/mods/cool/init.lua"));

        placed.Should().BeEquivalentTo(
            "archive/pc/mod/cool.archive",
            "bin/x64/plugins/cyber_engine_tweaks/mods/cool/init.lua"
        );
    }

    [Fact]
    public async Task LooseArchivesGoToTheModFolder()
    {
        // Vortex moves everything next to loose archives, documentation included.
        var placed = await InstallFiles(NexusArchiveName, Files("cool.archive", "readme.txt"));

        placed.Should().BeEquivalentTo(
            "archive/pc/mod/cool.archive",
            "archive/pc/mod/readme.txt"
        );
    }

    [Fact]
    public async Task DocsBesideGameFoldersGoToTheExtraFilesFolder()
    {
        var placed = await InstallFiles(NexusArchiveName, Files("archive/pc/mod/cool.archive", "readme.md"));

        placed.Should().BeEquivalentTo(
            "archive/pc/mod/cool.archive",
            "V2077/mod-extra-files/Cool Mod/readme.md"
        );
    }

    [Fact]
    public async Task ModFoldersAreNamedFromTheNexusFileName()
    {
        var placed = await InstallFiles(NexusArchiveName, Files("cool.reds"));

        placed.Should().BeEquivalentTo("r6/scripts/Cool Mod/cool.reds");
    }

    [Fact]
    public async Task REDmodsAreNamedFromTheirInfoJson()
    {
        var placed = await InstallFiles(NexusArchiveName, new Dictionary<string, string>
        {
            ["some folder/info.json"] = """{ "name": "Cool.Mod", "version": "1.0" }""",
            ["some folder/archives/cool.archive"] = "archive",
        });

        placed.Should().BeEquivalentTo(
            "mods/Cool_Mod/info.json",
            "mods/Cool_Mod/archives/cool.archive"
        );
    }

    [Fact]
    public async Task ArchivesNoLayoutFitsAreInstalledAsTheyAre()
    {
        var placed = await InstallFiles(NexusArchiveName, Files("tools/thing.exe", "tools/thing.cfg"));

        placed.Should().BeEquivalentTo("tools/thing.exe", "tools/thing.cfg");
    }

    [Fact]
    public async Task ArchivesVortexRefusesAreRefused()
    {
        var install = () => InstallFiles(NexusArchiveName, Files("csvmerge/CSVMerge.cmd"));

        (await install.Should().ThrowAsync<CyberpunkModRefusedException>())
            .WithMessage("*CSVMerge has been deprecated.*");
    }

    [Theory]
    // The folder is named from info.json, not from the folder in the archive (`Driver_Shotguns`), as Vortex does.
    [InlineData("one_mod.7z", "mods/Driver_Shotgun/info.json")]
    [InlineData("several_red_mods.7z", "mods/Maestros of Synth - SAMIZDAT RADIO/info.json")]
    public async Task REDmodArchivesInstall(string fileName, string infoJson)
    {
        var path = FileSystem.GetKnownPath(KnownPath.EntryDirectory).Combine("LibraryArchiveInstallerTests/Resources/" + fileName);
        await using var folder = TemporaryFileManager.CreateFolder();
        var copy = folder.Path.Combine(fileName);
        File.Copy(path.ToString(), copy.ToString());

        var archive = await RegisterLocalArchive(copy);
        var placed = await InstallArchive(archive);

        placed.Should().Contain(infoJson);
        placed.Should().OnlyContain(p => p.StartsWith("mods/"));
        placed.Should().HaveCount(archive.Children.Count);
    }

    private static Dictionary<string, string> Files(params string[] paths) => paths.ToDictionary(p => p, p => p);

    private async Task<string[]> InstallFiles(string archiveName, Dictionary<string, string> files)
    {
        await using var folder = TemporaryFileManager.CreateFolder();
        var path = folder.Path.Combine(archiveName);
        {
            await using var stream = path.Create();
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
            foreach (var (name, text) in files)
            {
                await using var entry = zip.CreateEntry(name).Open();
                await entry.WriteAsync(Encoding.UTF8.GetBytes(text));
            }
        }

        return await InstallArchive(await RegisterLocalArchive(path));
    }

    private async Task<string[]> InstallArchive(LibraryArchive.ReadOnly archive)
    {
        var loadout = await CreateLoadout();
        var group = await Install(typeof(CyberpunkLayoutInstaller), loadout, archive);
        return ChildrenFilesAndHashes(group).Select(f => f.GamePath.Path.ToString()).ToArray();
    }
}
