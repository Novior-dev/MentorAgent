using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Novior.MentorAgent.Tests.Docs;

/// <summary>
/// The short README at the repository's root, GitHub's front page. The long one moved to
/// <c>Novior.MentorAgent/README.md</c>: it is the package's, the one nuget.org shows and the one the documentation
/// suites read. The short one only points at things, so a later move would break it without any other test seeing.
/// </summary>
public sealed class RootReadmeTests
{
    private static readonly string Text = File.ReadAllText(Path.Combine(RepoFiles.Root, "README.md"));

    [Fact]
    public void Every_relative_link_of_the_root_readme_reaches_a_file_or_folder_of_the_repository()
    {
        var links = Regex.Matches(Text, @"\]\((?!https?://|#|mailto:)(?<path>[^)\s#]+)(?:#[^)]*)?\)")
                         .Select(m => m.Groups["path"].Value)
                         .Distinct()
                         .ToList();

        links.Should().Contain("Novior.MentorAgent/README.md").And.Contain("LICENSE");
        string.Join(", ", links.Where(l => !File.Exists(Path.Combine(RepoFiles.Root, l))
                                        && !Directory.Exists(Path.Combine(RepoFiles.Root, l))))
              .Should().BeEmpty();
    }

    [Fact]
    public void Every_image_of_the_root_readme_is_a_file_of_the_repository()
    {
        // GitHub shows <img src> relative to the root; a moved or misspelt image is a broken picture on the front page.
        var images = Regex.Matches(Text, @"<img\s[^>]*\bsrc=""(?<path>[^""]+)""")
                          .Select(m => m.Groups["path"].Value)
                          .ToList();

        images.Should().Contain("docs/images/widget-confirmation.png");
        string.Join(", ", images.Where(i => !File.Exists(Path.Combine(RepoFiles.Root, i)))).Should().BeEmpty();
    }

    // The package READMEs are shown by nuget.org, which has no repository to resolve a relative path against, so
    // their pictures are absolute addresses into the GitHub snapshot's main branch.
    private const string RawMain = "https://raw.githubusercontent.com/Novior-dev/MentorAgent/main/";

    [Fact]
    public void Every_raw_GitHub_address_of_the_readmes_names_a_file_of_the_repository()
    {
        // Both forms: inline ![alt](address) and a reference definition [name]: address.
        // NUGET.md is the page nuget.org shows for Novior.MentorAgent, in place of its long README.
        var addresses = RepoFiles.Readmes.Values.Append(Path.Combine(RepoFiles.Root, "README.md")).Append(NuGetPageTests.Page)
                                 .SelectMany(f => Regex.Matches(File.ReadAllText(f),
                                                                @"(?:\]\(|^\s{0,3}\[[^\]]+\]:\s*)(?<url>https://raw\.githubusercontent\.com/[^)\s""'>]+)",
                                                                RegexOptions.Multiline)
                                                    .Select(m => (File: Path.GetRelativePath(RepoFiles.Root, f), Url: m.Groups["url"].Value)))
                                 .ToList();

        addresses.Should().Contain(a => a.Url == RawMain + "docs/images/widget-confirmation-400.png");
        addresses.Should().Contain(a => a.File == Path.GetRelativePath(RepoFiles.Root, NuGetPageTests.Page),
                                   "the page nuget.org shows has its picture");
        string.Join(", ", addresses.Where(a => !a.Url.StartsWith(RawMain, StringComparison.Ordinal))
                                   .Select(a => $"{a.File}: {a.Url}"))
              .Should().BeEmpty("a raw address outside the snapshot's main branch is not a file this repository can promise");
        string.Join(", ", addresses.Where(a => a.Url.StartsWith(RawMain, StringComparison.Ordinal)
                                            && !File.Exists(Path.Combine(RepoFiles.Root, a.Url[RawMain.Length..])))
                                   .Select(a => $"{a.File}: {a.Url}"))
              .Should().BeEmpty();
    }

    [Fact]
    public void The_package_packs_its_nuget_page_as_its_readme_not_a_readme_of_the_repository()
    {
        // nuget.org shows the package's README.md: packed from NUGET.md, a short page with absolute links. Packed from
        // ..\README.md it would show GitHub's front page, and from README.md the long reference, whose relative links
        // nuget.org cannot follow. The long one stays the one the documentation suites read.
        var csproj = File.ReadAllText(Path.Combine(RepoFiles.Root, RepoFiles.Core, RepoFiles.Core + ".csproj"));

        csproj.Should().Contain(@"<PackageReadmeFile>README.md</PackageReadmeFile>");
        csproj.Should().Contain(@"<None Include=""NUGET.md"" Pack=""true"" PackagePath=""README.md"" />");
        csproj.Should().NotContain(@"<None Include=""README.md""");
        csproj.Should().NotContain(@"..\README.md");
        RepoFiles.Readmes["core"].Should().Be(Path.Combine(RepoFiles.Root, RepoFiles.Core, "README.md"));
    }
}
