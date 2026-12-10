using System.Text.RegularExpressions;
using FluentAssertions;
using NexusMods.App.UI.Pages.Changelog;

namespace NexusMods.UI.Tests;

public class ChangelogTests
{
    private static DirectoryInfo FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "CHANGELOG.md")) &&
                Directory.Exists(Path.Combine(directory.FullName, ".github", "workflows")))
                return directory;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("No repository root above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void TheChangelogHasASectionForThePackagedVersion()
    {
        var root = FindRepositoryRoot().FullName;
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "pr-builds.yaml"));
        var appVersions = Regex.Matches(workflow, "AppVersion: \"([0-9.]+)\"").Select(m => m.Groups[1].Value).Distinct().ToArray();
        appVersions.Should().ContainSingle(because: "both packager jobs build the same version");

        var changelog = ParsedChangelog.Parse(File.ReadAllText(Path.Combine(root, "CHANGELOG.md")));
        var version = Version.Parse(appVersions[0]);

        changelog.GetVersionSection(version).Should().StartWith($"# v{version} ");
    }

    [Fact]
    public void TheChangelogListsOnlyLilypadReleasesNewestFirst()
    {
        var changelog = ParsedChangelog.Parse(File.ReadAllText(Path.Combine(FindRepositoryRoot().FullName, "CHANGELOG.md")));
        var versions = changelog.Versions.Select(kv => kv.Key).ToArray();

        versions.Should().Contain(new Version(0, 0, 4)).And.Contain(new Version(0, 5, 0));
        versions.Should().BeInDescendingOrder();
        versions.Should().OnlyHaveUniqueItems();
    }
}
