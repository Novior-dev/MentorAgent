using System.IO.Compression;
using System.Text.RegularExpressions;
using FluentAssertions;
using Novior.MentorAgent.Tests.Harness;
using Novior.MentorAgent.Tests.Templates;
using Xunit;

namespace Novior.MentorAgent.Tests.Docs;

/// <summary>
/// <c>Novior.MentorAgent/NUGET.md</c>, the page nuget.org shows for Novior.MentorAgent: packed as the package's README in
/// place of the long reference. nuget.org has no repository to resolve a relative link against, and the page is fixed in
/// each version once published; and the face of the packages, their icon, is the widget's default avatar.
/// </summary>
public sealed class NuGetPageTests
{
    internal static readonly string Page = Path.Combine(RepoFiles.Root, RepoFiles.Core, "NUGET.md");
    private static readonly string Text = File.ReadAllText(Page);
    private static readonly string Icon = Path.Combine(RepoFiles.Root, RepoFiles.Core, "IconMA.png");

    [Fact]
    public void Every_link_of_the_nuget_page_is_an_absolute_address()
    {
        // Inline [text](link) and ![alt](link), and reference definitions [name]: link.
        var links = Regex.Matches(Text, @"\]\((?<link>[^)\s]+)\)|^\s{0,3}\[[^\]]+\]:\s*(?<link>\S+)", RegexOptions.Multiline)
                         .Select(m => m.Groups["link"].Value)
                         .ToList();

        links.Should().Contain("https://www.nuget.org/packages/Novior.MentorAgent.Server");
        string.Join(", ", links.Where(l => !l.StartsWith("https://", StringComparison.Ordinal))).Should().BeEmpty(
            "nuget.org has no repository to resolve a relative link or an anchor against");
    }

    [Fact]
    public void The_nuget_page_names_no_version_of_the_packages()
    {
        // The page is fixed in the version it ships with: a package version or a ?v= written there would be the next
        // release's chore, which ReleaseReadinessTests does for the READMEs it knows, not for this one. The version the
        // migration starts from is history, and stays.
        Text.Should().NotContain("?v=");
        Regex.IsMatch(Text, @"Version=""|--version\b").Should().BeFalse(
            "a package version on the page would go stale with the next release");
    }

    [Fact]
    public void The_quick_start_of_the_nuget_page_is_the_one_of_the_root_readme()
    {
        var page = QuickStartBlocks(Text);

        page.Should().HaveCount(3, "the packages to add, the registration and the action, and the widget");
        page.Should().Equal(QuickStartBlocks(File.ReadAllText(Path.Combine(RepoFiles.Root, "README.md"))),
            "the code nuget.org shows is the code GitHub's front page shows");
    }

    [Fact]
    public void The_widgets_default_avatar_is_the_packages_icon()
    {
        File.ReadAllBytes(Path.Combine(RepoFiles.Root, RepoFiles.Abstractions, "wwwroot", "IconMA.png"))
            .Should().Equal(File.ReadAllBytes(Icon), "the widget and the packages show the same logo");
    }

    [ReleaseGateFact("it reads the packages of the Release build")]
    public void The_built_packages_carry_the_nuget_page_and_the_logo()
    {
        var version = TemplateTests.Version;
        foreach (var id in RepoFiles.Packages)
        {
            var nupkg = Path.Combine(RepoFiles.Root, id, "bin", "Release", $"{id}.{version}.nupkg");
            File.Exists(nupkg).Should().BeTrue($"`dotnet build {RepoFiles.Solution} -c Release` writes {Path.GetFileName(nupkg)}");
            File.GetLastWriteTimeUtc(nupkg).Should().BeOnOrAfter(File.GetLastWriteTimeUtc(Icon),
                $"{Path.GetFileName(nupkg)} is older than the logo: it is from an earlier build");
            using var zip = ZipFile.OpenRead(nupkg);

            Read(zip, "IconMA.png").Should().Equal(File.ReadAllBytes(Icon), $"{id} carries the logo as its icon");
            if (id == RepoFiles.Core)
                Read(zip, "README.md").Should().Equal(File.ReadAllBytes(Page), $"{id} carries NUGET.md as its README");
        }
    }

    /// <summary>The fenced code blocks of the "## Quick start" section, line endings aside.</summary>
    private static List<string> QuickStartBlocks(string markdown)
    {
        var text = markdown.Replace("\r\n", "\n");
        var start = text.IndexOf("\n## Quick start\n", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, "the page has a Quick start");
        var end = text.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        var section = end < 0 ? text[start..] : text[start..end];
        return Regex.Matches(section, @"^```[^\n]*\n.*?^```", RegexOptions.Multiline | RegexOptions.Singleline)
                    .Select(m => m.Value)
                    .ToList();
    }

    private static byte[] Read(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        entry.Should().NotBeNull($"the package has {name}");
        using var stream = entry!.Open();
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}
