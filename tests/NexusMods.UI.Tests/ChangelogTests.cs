using System.Diagnostics;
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

        // The packaged version is computed by GitVersion from the git tags (.gitversion.yml);
        // the workflow no longer carries a version number. A release is built from its vX.Y.Z
        // tag, and GitVersion turns a tagged commit into exactly that version, so the version
        // the release packages is the newest tag -- and the changelog must document it.
        var releasedVersion = LatestReleasedVersion(root);

        var changelog = ParsedChangelog.Parse(File.ReadAllText(Path.Combine(root, "CHANGELOG.md")));
        changelog.GetVersionSection(releasedVersion).Should().StartWith($"# v{releasedVersion} ");
    }

    [Fact]
    public void ThePackagedVersionComesFromGitVersionNotAHardcodedNumber()
    {
        var root = FindRepositoryRoot().FullName;

        File.Exists(Path.Combine(root, ".gitversion.yml")).Should()
            .BeTrue(because: "GitVersion computes the version from the git tags");

        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "pr-builds.yaml"));
        workflow.Should().Contain("gitversion", because: "the PR Builds workflow computes the version with GitVersion");
        Regex.Matches(workflow, "AppVersion: \"[0-9]").Should().BeEmpty(
            because: "the workflow passes the computed version, never a hardcoded one");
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

    /// <summary>
    /// The newest vX.Y.Z tag reachable from HEAD -- the version a release build from a tag packages.
    /// </summary>
    private static Version LatestReleasedVersion(string repositoryRoot)
    {
        var startInfo = new ProcessStartInfo("git", "tag --merged HEAD --list \"v[0-9]*\" --sort=-v:refname")
        {
            WorkingDirectory = repositoryRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(startInfo) ??
            throw new InvalidOperationException("Could not start git to list the release tags.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git tag failed in {repositoryRoot}: {error}");

        var tag = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(tag => Regex.IsMatch(tag, @"^v[0-9]+\.[0-9]+\.[0-9]+$"));

        if (tag is null || !Version.TryParse(tag.TrimStart('v'), out var version))
            throw new InvalidOperationException(
                $"No vX.Y.Z tag found in {repositoryRoot}; the checkout must fetch tags (fetch-depth: 0).");

        return version;
    }
}
