using FluentAssertions;
using NexusMods.Native.Games;

namespace NexusMods.Native.Tests;

public sealed class NativeGameFolderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("lilypad-game-folder-");

    private static readonly GameFolderSignature Cyberpunk = new("cp", "bin/x64/Cyberpunk2077.exe", [1091500u], [1423049311UL]);

    public void Dispose() => _root.Delete(recursive: true);

    private void Write(string relativePath, byte[] contents)
    {
        var path = Path.Combine(_root.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, contents);
    }

    [Fact]
    public void MissingFolderDoesNotExist()
    {
        var result = NativeGameFolder.Inspect(Path.Combine(_root.FullName, "nope"), [Cyberpunk], searchNearby: true);
        result.Exists.Should().BeFalse();
        result.Matches.Should().BeEmpty();
    }

    [Fact]
    public void RelativePathIsRefused()
    {
        var act = () => NativeGameFolder.Inspect("games/cyberpunk", [Cyberpunk], searchNearby: false);
        act.Should().Throw<NativeCallException>();
    }

    [Fact]
    public void SteamLibraryFolderComesBackWithItsSteamDetails()
    {
        const string library = "Steam Library/steamapps";
        Write($"{library}/common/Cyberpunk 2077/bin/x64/Cyberpunk2077.exe", "MZ\0\0"u8.ToArray());
        Write($"{library}/compatdata/1091500/pfx/user.reg", []);
        Write($"{library}/appmanifest_1091500.acf", """
            "AppState"
            {
                "appid"  "1091500"
                "installdir"  "Cyberpunk 2077"
                "buildid"  "17134712"
                "LastOwner"  "76561190000000000"
                "InstalledDepots"
                {
                    "1091501" { "manifest" "5524772468349393427" "size" "1" }
                }
            }
            """u8.ToArray());

        var steamapps = Path.Combine(_root.FullName, "Steam Library", "steamapps");
        var game = Path.Combine(steamapps, "common", "Cyberpunk 2077");

        // picked a folder inside the game
        var result = NativeGameFolder.Inspect(Path.Combine(game, "bin"), [Cyberpunk], searchNearby: true);
        result.Exists.Should().BeTrue();

        var match = result.Matches.Should().ContainSingle().Subject;
        match.Id.Should().Be("cp");
        match.Root.Should().Be(game);
        match.Exact.Should().BeFalse();
        match.Platform.Should().Be(GameFolderPlatform.Windows);
        match.Gog.Should().BeNull();

        match.Steam.Should().NotBeNull();
        match.Steam!.AppId.Should().Be(1091500u);
        match.Steam.BuildId.Should().Be("17134712");
        match.Steam.ManifestIds.Should().Equal("5524772468349393427");
        match.Steam.LastOwner.Should().Be(76561190000000000UL);
        match.Steam.Steamapps.Should().Be(steamapps);
        match.Steam.WinePrefix.Should().Be(Path.Combine(steamapps, "compatdata", "1091500", "pfx"));
    }

    [Fact]
    public void GogFolderComesBackWithItsBuildAndDlcs()
    {
        Write("bin/x64/Cyberpunk2077.exe", [0x7F, (byte)'E', (byte)'L', (byte)'F']);
        Write("goggame-1423049311.info", """{"buildId":"57680000000000000","gameId":"1423049311","rootGameId":"1423049311"}"""u8.ToArray());
        Write("goggame-1256837418.info", """{"buildId":"57680000000000000","gameId":"1256837418","rootGameId":"1423049311"}"""u8.ToArray());

        var match = NativeGameFolder.Inspect(_root.FullName, [Cyberpunk], searchNearby: false).Matches.Should().ContainSingle().Subject;
        match.Exact.Should().BeTrue();
        match.Platform.Should().Be(GameFolderPlatform.Linux);
        match.Steam.Should().BeNull();
        match.Gog.Should().NotBeNull();
        match.Gog!.ProductId.Should().Be(1423049311UL);
        match.Gog.BuildId.Should().Be("57680000000000000");
        match.Gog.DlcProductIds.Should().Equal(1256837418UL);
    }
}
