using System.Text;
using FluentAssertions;
using NexusMods.Games.Larian.BaldursGate3.Utils.LsxXmlParsing;
using NexusMods.Games.Larian.BaldursGate3.Utils.PakParsing;
using NexusMods.Paths;

namespace NexusMods.Games.Larian.Tests.BaldursGate3;

public class BG3PakParsingTests
{
    private readonly IFileSystem _fs;

    public BG3PakParsingTests(IFileSystem fs)
    {
        _fs = fs;
    }

    [Theory]
    [InlineData("AllItems.pak")]
    [InlineData("dnd5rbardcollegeofswordshomebr-hu6v.pak")]
    [InlineData("MoreSpellSlotsAndFeats.pak")]
    [InlineData("Waypoint Inside Emerald Grove.pak")]
    [InlineData("Carry Weight Increased 9000 - X900.pak")]
    [InlineData("MetamagicExtendedQuickenedSP2.pak")]
    public async Task ParsePakMeta_ShouldParseCorrectly(string pakFilePath)
    {
        var fullPath = _fs.GetKnownPath(KnownPath.EntryDirectory).Combine("BaldursGate3/Resources/PakFiles/" + pakFilePath);
        await using var pakFileStream = File.OpenRead(fullPath.ToString());
        var metaFileData = PakFileParser.ParsePakMeta(pakFileStream).MetaFileData;
        var sb = new StringBuilder();
        
        sb.AppendLine("ModuleShortDesc:");
        sb.Append(LsxXmlFormat.SerializeModuleShortDesc(metaFileData.ModuleShortDesc));
        sb.AppendLineN();
        var semanticVersion = metaFileData.ModuleShortDesc.SemanticVersion;
        sb.AppendLine($"Version: {semanticVersion.Major}.{semanticVersion.Minor}.{semanticVersion.Patch}.{semanticVersion.Build}");
        
        foreach (var dependency in metaFileData.Dependencies)
        {
            sb.AppendLine("Dependency:");
            sb.Append(LsxXmlFormat.SerializeModuleShortDesc(dependency));
            sb.AppendLineN();
            var ver = dependency.SemanticVersion;
            sb.AppendLine($"SemanticVersion: {ver.Major}.{ver.Minor}.{ver.Patch}.{ver.Build}");
        }
        await Verify(sb.ToString()).UseParameters(pakFilePath);
    }
    
    [Fact]
    public async Task ParsePakMeta_ShouldThrowOnBadPak()
    {
        var fullPath = _fs.GetKnownPath(KnownPath.EntryDirectory).Combine("BaldursGate3/Resources/PakFiles/malformed.pak");
        await using var pakFileStream = File.OpenRead(fullPath.ToString());
        {
            var act = () => PakFileParser.ParsePakMeta(pakFileStream);
            act.Should().Throw<InvalidDataException>();
        }
    }

    [Fact]
    public void AFileListBeyondTwoGigabytesIsRead()
    {
        using var pak = PakFileBuilder.CreateLarge(3L * 1024 * 1024 * 1024, ("Mods/Test/meta.lsx", PakFileBuilder.Meta("Test", "test-id")));
        PakFileParser.ParsePakMeta(pak).MetaFileData.ModuleShortDesc.Name.Should().Be("Test");
    }

    [Theory]
    [InlineData("{ \"RequiredVersion\": 20 }")]
    [InlineData("\uFEFF{ \"RequiredVersion\": 20 }")]
    [InlineData("{ // comment\n \"FeatureFlags\": [\"Lua\",], \"RequiredVersion\": 20, }")]
    public void TheScriptExtenderConfigIsReadLeniently(string config)
    {
        using var pak = new MemoryStream(PakFileBuilder.Create(
            ("Mods/Test/meta.lsx", PakFileBuilder.Meta("Test", "test-id")),
            ("Mods/Test/ScriptExtender/Config.json", config)));
        PakFileParser.ParsePakMeta(pak).ScriptExtenderConfigMetadata.Value.SeRequiredVersion.Should().Be(20);
    }

    [Theory]
    [InlineData("<save>", "{}")]
    [InlineData(null, "{ not json")]
    public void InvalidFilesInThePakMakeItInvalid(string? meta, string config)
    {
        using var pak = new MemoryStream(PakFileBuilder.Create(
            ("Mods/Test/meta.lsx", meta ?? PakFileBuilder.Meta("Test", "test-id")),
            ("Mods/Test/ScriptExtender/Config.json", config)));
        var parse = () => PakFileParser.ParsePakMeta(pak);
        parse.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void PartsOfTheGameAreNotDependencies()
    {
        using var pak = new MemoryStream(PakFileBuilder.Create(("Mods/Test/meta.lsx", PakFileBuilder.Meta("Test", "test-id",
            ("GustavX", "cb555efe-2d9e-131f-8195-a89329d218ea"),
            ("Library", "library-id")))));
        PakFileParser.ParsePakMeta(pak).MetaFileData.Dependencies.Select(dependency => dependency.Name).Should().Equal("Library");
    }
}
