using System.Text;
using FluentAssertions;
using NexusMods.Native.Steam;

namespace NexusMods.Native.Tests;

public sealed class NativeSteamAccountTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("lilypad-steam-account-");

    public void Dispose() => _root.Delete(recursive: true);

    private string Folder => Path.Combine(_root.FullName, "steam");

    private static string Token(string payload)
        => "eyJhbGciOiJFZERTQSJ9." + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".c2ln";

    [Fact]
    public void SignedOutWithoutAFile()
    {
        NativeSteamAccount.Status(Folder).SignedIn.Should().BeFalse();
        NativeSteamAccount.Credentials(Folder).Should().BeNull();
    }

    [Fact]
    public void SaveReadAndSignOut()
    {
        var token = Token("""{"sub":"76561197960287930","exp":1800000000}""");
        var saved = NativeSteamAccount.Save(Folder, "someone", token);
        saved.Should().Be(new SteamAccountStatus(true, "someone", 76561197960287930UL, 1800000000L));

        NativeSteamAccount.Status(Folder).Should().Be(saved);
        NativeSteamAccount.Credentials(Folder).Should().Be(new SteamCredentials("someone", token));
        NativeSteamAccount.Credentials(Folder)!.ToString().Should().NotContain(token, "the token must not end up in logs");

        NativeSteamAccount.SignOut(Folder).SignedIn.Should().BeFalse();
        NativeSteamAccount.Status(Folder).SignedIn.Should().BeFalse();
    }

    [Fact]
    public void ReadsTheFileOlderBuildsWrote()
    {
        // What the old C# AuthData class wrote with System.Text.Json
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "auth"), """{"Username":"someone","RefreshToken":"token"}""");

        NativeSteamAccount.Credentials(Folder).Should().Be(new SteamCredentials("someone", "token"));
    }
}
