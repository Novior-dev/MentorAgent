using System.IO.Compression;
using System.Xml.Linq;
using FluentAssertions;
using Novior.MentorAgent.Tests.Docs;
using Novior.MentorAgent.Tests.Harness;
using Novior.MentorAgent.Tests.Templates;
using Xunit;

namespace Novior.MentorAgent.Tests.Analyzers;

/// <summary>
/// Story 1557 — the analyzers are not a package of their own: Novior.MentorAgent carries them in
/// <c>analyzers/dotnet/cs</c>, and the packages built on it (Server, Declarative) pass them on to an application that
/// references one of those alone. By default pack writes a dependency with <c>exclude="Build,Analyzers"</c>.
/// </summary>
public sealed class AnalyzerPackageTests
{
    private const string AnalyzersProject = "Novior.MentorAgent.Analyzers";

    private static XDocument Project(string name) => XDocument.Load(Path.Combine(RepoFiles.Root, name, name + ".csproj"));

    private static XElement ReferenceTo(XDocument project, string name)
        => project.Descendants("ProjectReference")
            .Single(r => ((string?)r.Attribute("Include") ?? "").EndsWith($"\\{name}.csproj", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void The_core_package_carries_the_analyzers_and_neither_references_nor_depends_on_them()
    {
        var core = Project(RepoFiles.Core);

        var reference = ReferenceTo(core, AnalyzersProject);
        ((string?)reference.Attribute("ReferenceOutputAssembly")).Should().Be("false", "the core assembly does not use the analyzers");
        ((string?)reference.Attribute("PrivateAssets")).Should().Be("all", "the analyzers are not a dependency of the package");

        var packed = core.Descendants("None")
            .Where(n => (string?)n.Attribute("Pack") == "true")
            .Where(n => ((string?)n.Attribute("PackagePath") ?? "").StartsWith("analyzers", StringComparison.OrdinalIgnoreCase))
            .Select(n => ((string?)n.Attribute("Include"), (string?)n.Attribute("PackagePath")));
        packed.Should().Equal([($@"..\{AnalyzersProject}\bin\$(Configuration)\netstandard2.0\{AnalyzersProject}.dll", @"analyzers\dotnet\cs\")],
            "the compiler of a C# project loads the analyzers of a package from analyzers/dotnet/cs");

        var analyzers = Project(AnalyzersProject);
        analyzers.Descendants("TargetFramework").Single().Value.Should().Be("netstandard2.0",
            "the compiler loads analyzers built for netstandard2.0, in Visual Studio and in the dotnet CLI");
        analyzers.Descendants("IsPackable").Single().Value.Should().Be("false", "not an eighth package");
        analyzers.Descendants("PackageReference").Single(r => (string?)r.Attribute("Include") == "Microsoft.CodeAnalysis.CSharp")
            .Attribute("PrivateAssets")!.Value.Should().Be("all", "the compiler API is not a dependency of anything that references the project");
    }

    [Theory]
    [InlineData(RepoFiles.Server)]
    [InlineData(RepoFiles.Declarative)]
    public void A_package_built_on_the_core_passes_its_analyzers_on(string package)
    {
        var declared = (string?)ReferenceTo(Project(package), RepoFiles.Core).Attribute("PrivateAssets");
        declared.Should().NotBeNull("without PrivateAssets pack writes the dependency with exclude=\"Build,Analyzers\"");

        var privateAssets = (declared ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        privateAssets.Should().Contain("build", "the build folder of the core package stays out, as before")
            .And.NotContain(a => a.Equals("analyzers", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Story 1557 — the analyzers reach an application through the packages of this build, also one that references only
/// Novior.MentorAgent.Server, and run in its build. Builds a project from the packages, with no source on the network.
/// </summary>
[Collection(TemplateBuildCollection.Name)]
public sealed class AnalyzerPackageBuildTests
{
    [ReleaseGateFact("it builds a project from the packages of this build, which takes a minute")]
    [Trait("Rule", "scan.public-instance-declared")]
    public async Task An_application_that_references_only_the_Server_package_gets_the_warnings_of_the_core_package()
    {
        var version = TemplateTests.Version;
        var work = Directory.CreateTempSubdirectory("mentoragent-analyzers-").FullName;
        try
        {
            var feed = Directory.CreateDirectory(Path.Combine(work, "feed")).FullName;
            foreach (var id in RepoFiles.Packages)
            {
                var nupkg = Path.Combine(RepoFiles.Root, id, "bin", "Release", $"{id}.{version}.nupkg");
                File.Exists(nupkg).Should().BeTrue($"`dotnet build {RepoFiles.Solution} -c Release` writes {Path.GetFileName(nupkg)}");
                File.Copy(nupkg, Path.Combine(feed, Path.GetFileName(nupkg)));
            }

            using (var core = ZipFile.OpenRead(Path.Combine(feed, $"{RepoFiles.Core}.{version}.nupkg")))
                core.Entries.Select(e => e.FullName).Should().Contain("analyzers/dotnet/cs/Novior.MentorAgent.Analyzers.dll");
            using (var server = ZipFile.OpenRead(Path.Combine(feed, $"{RepoFiles.Server}.{version}.nupkg")))
            {
                using var reader = new StreamReader(server.Entries.Single(e => e.FullName.EndsWith(".nuspec")).Open());
                var nuspec = XDocument.Parse(await reader.ReadToEndAsync());
                var exclude = nuspec.Descendants().Single(e => e.Name.LocalName == "dependency" && (string?)e.Attribute("id") == RepoFiles.Core)
                    .Attribute("exclude")?.Value ?? "";
                exclude.Should().NotContain("Analyzers", "the Server package passes the analyzers of the core package on");
            }

            var project = Directory.CreateDirectory(Path.Combine(work, "Shop")).FullName;
            await File.WriteAllTextAsync(Path.Combine(project, "nuget.config"), TemplateBuildTests.NuGetConfig(feed, Path.Combine(work, "packages")));
            await File.WriteAllTextAsync(Path.Combine(project, "Shop.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="{RepoFiles.Server}" Version="{version}" />
                  </ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(project, "Program.cs"), "WebApplication.CreateBuilder(args).Build().Run();\n");
            await File.WriteAllTextAsync(Path.Combine(project, "Orders.cs"), """
                using Novior.MentorAgent.Attributes;

                public class Orders
                {
                    [MentorAction(Description = "Lists the orders")]
                    public string List() => "";

                    [MentorAction(Description = "Counts the orders")]
                    public static string Count() => "";
                }
                """);

            var output = await TemplateBuildTests.DotnetAsync(project, "build", "Shop.csproj", "-c", "Release", "-o", Path.Combine(work, "out"));

            // The code and the message, not the word before them, which a localized SDK translates.
            output.Should().Contain("MENTORAR001: [MentorAction] on Orders.Count has no effect: the method is static.",
                "the analyzers of the core package run in the build of an application that references only the Server package");
            output.Should().NotContain("Orders.List", "a public instance method is an action");
            output.Should().NotContain("AD0001", "an analyzer that throws reports nothing")
                .And.NotContain("CS8032", "an analyzer the compiler cannot load reports nothing");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
