using System.Collections.Immutable;
using System.Reflection;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Novior.MentorAgent.Attributes;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Options;

namespace Novior.MentorAgent.Tests.Analyzers;

/// <summary>
/// Story 1557 — runs an analyzer of Novior.MentorAgent.Analyzers on code compiled in the test, as the compiler of an
/// application runs it: the code references the framework and Novior.MentorAgent, and has to compile before its warnings
/// mean anything. No package of Roslyn's test tooling: a compilation and <see cref="CompilationWithAnalyzers"/> are enough.
/// The same code can also be loaded, so that a test compares the warnings with what MentorAgent does with it at startup.
/// </summary>
internal static class AnalyzerHarness
{
    /// <summary>
    /// The framework the tests run on, from the host's trusted assemblies, without MentorAgent's own: those are added as
    /// the test asks, so that a compilation can also be one of a project that does not reference MentorAgent.
    /// </summary>
    private static readonly Lazy<IReadOnlyList<string>> Framework = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path => !Path.GetFileName(path).StartsWith("Novior.MentorAgent", StringComparison.OrdinalIgnoreCase))
            .ToList());

    private static IEnumerable<string> MentorAgentAssemblies() =>
        [typeof(MentorActionAttribute).Assembly.Location, typeof(global::Novior.MentorAgent.Abstractions.Models.PageContextSnapshot).Assembly.Location];

    private static CSharpCompilation Compile(string source, bool referenceMentorAgent, string assemblyName)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest), path: "Actions.cs");
        var references = (referenceMentorAgent ? Framework.Value.Concat(MentorAgentAssemblies()) : Framework.Value)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(assemblyName, [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString())
            .Should().BeEmpty("the code the analyzer reads has to compile");
        return compilation;
    }

    /// <summary>The warnings <paramref name="analyzer"/> gives on <paramref name="source"/>, in the order of the source.</summary>
    internal static async Task<IReadOnlyList<Diagnostic>> RunAsync(
        DiagnosticAnalyzer analyzer, string source, bool referenceMentorAgent = true)
    {
        var compilation = Compile(source, referenceMentorAgent, "AnalyzerSubject");

        var failures = new List<Exception>();
        var options = new CompilationWithAnalyzersOptions(
            new AnalyzerOptions(ImmutableArray<AdditionalText>.Empty),
            onAnalyzerException: (exception, _, _) => failures.Add(exception),
            concurrentAnalysis: false,
            logAnalyzerExecutionTime: false);
        var diagnostics = await compilation.WithAnalyzers([analyzer], options).GetAnalyzerDiagnosticsAsync();

        failures.Should().BeEmpty("an analyzer that throws reports nothing in the application's build");
        return diagnostics.OrderBy(d => d.Location.SourceSpan.Start).ToList();
    }

    /// <summary>
    /// <paramref name="source"/> compiled and loaded, with a name of its own each time: the assembly MentorAgent would scan
    /// or register from. It binds to the Novior.MentorAgent the tests already run.
    /// </summary>
    internal static Assembly Load(string source)
    {
        var compilation = Compile(source, referenceMentorAgent: true, "AnalyzerSubject" + Guid.NewGuid().ToString("N"));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString())
            .Should().BeEmpty("the code has to load");
        return Assembly.Load(image.ToArray());
    }

    /// <summary>What the scan of MentorAgent finds in <paramref name="assembly"/>, as an application that scans it.</summary>
    internal static DiscoveryResult Discover(Assembly assembly) =>
        new MentorDiscoveryService(
            Microsoft.Extensions.Options.Options.Create(new MentorOptions
            {
                AppName = "AnalyzerParity",
                ScanAssemblies = [assembly],
            }),
            NullLogger<MentorDiscoveryService>.Instance).Discover();

    /// <summary>The method a warning is written on, as <c>Type.Method</c> from the source.</summary>
    internal static string MethodOf(Diagnostic diagnostic)
    {
        var node = diagnostic.Location.SourceTree!.GetRoot().FindNode(diagnostic.Location.SourceSpan);
        var method = node.AncestorsAndSelf().OfType<MethodDeclarationSyntax>().First();
        var type = method.Ancestors().OfType<BaseTypeDeclarationSyntax>().First();
        return $"{type.Identifier.Text}.{method.Identifier.Text}";
    }

    /// <summary>The class a warning is written on, or in, by its name in the source.</summary>
    internal static string TypeOf(Diagnostic diagnostic)
    {
        var node = diagnostic.Location.SourceTree!.GetRoot().FindNode(diagnostic.Location.SourceSpan);
        return node.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().First().Identifier.Text;
    }
}
