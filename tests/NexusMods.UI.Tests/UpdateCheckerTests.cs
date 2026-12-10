using System.Runtime.InteropServices;
using FluentAssertions;
using NexusMods.App.UI.Overlays.Updater;
using NexusMods.Networking.GitHub;
using NexusMods.Networking.GitHub.DTOs;
using NexusMods.Paths;
using NexusMods.Sdk;

namespace NexusMods.UI.Tests;

public class UpdateCheckerTests
{
    private static readonly OSPlatform[] Platforms = [OSPlatform.Linux, OSPlatform.Windows];
    private static readonly InstallationMethod[] InstallationMethods = Enum.GetValues<InstallationMethod>();

    [Theory]
    [MemberData(nameof(TestData_Matches))]
    public void Test_Matches(string fileName, OSPlatform platform, InstallationMethod installationMethod)
    {
        // NOTE(erri120): tests all permutations and makes sure that the givenFile only matches the provided platform and method
        foreach (var otherPlatform in Platforms)
        {
            var os = new OSInformation(otherPlatform);
            foreach (var otherMethod in InstallationMethods)
            {
                var expected = otherMethod == installationMethod && otherPlatform.Equals(platform);
                var actual = UpdateChecker.Matches(fileName, os, otherMethod);
                actual.Should().Be(expected, because: $"fileName={fileName} platform={otherPlatform} method={otherMethod}");
            }
        }
    }

    [Fact]
    public void Test_MinorVersionReleasesSortAfterPatchOnlyReleases()
    {
        // Lilypad released 0.0.1 to 0.0.4, then switched to minor versions starting at 0.5.0.
        Release[] releases = [MakeRelease("v0.0.4"), MakeRelease("v0.5.0"), MakeRelease("v0.0.1"), MakeRelease("v0.0.10")];
        Array.Sort(releases, ReleaseTagComparer.Instance);

        releases.Select(r => r.TagName).Should().Equal("v0.0.1", "v0.0.4", "v0.0.10", "v0.5.0");
        releases[^1].TryGetVersion(out var latest).Should().BeTrue();
        latest!.CompareTo(new Version(0, 0, 4)).Should().BePositive();
        latest.CompareTo(new Version(0, 5, 0)).Should().Be(0);
    }

    private static Release MakeRelease(string tagName) => new(
        Url: "", AssetsUrl: "", HtmlUrl: "", Id: 0, TagName: tagName, TargetCommitish: "main", Name: tagName,
        IsDraft: false, IsPrerelease: true, CreatedAt: DateTimeOffset.UnixEpoch, PublishedAt: DateTimeOffset.UnixEpoch,
        Assets: [], TarballUrl: "", ZipballUrl: "", Body: ""
    );

    public static TheoryData<string, OSPlatform, InstallationMethod> TestData_Matches()
    {
        return new TheoryData<string, OSPlatform, InstallationMethod>
        {
            { "App.linux-x64.zip", OSPlatform.Linux, InstallationMethod.Archive },
            { "App.win-x64.zip", OSPlatform.Windows, InstallationMethod.Archive },
            { "App.exe", OSPlatform.Windows, InstallationMethod.InnoSetup },
            { "App.AppImage", OSPlatform.Linux, InstallationMethod.AppImage},
        };
    }
}
