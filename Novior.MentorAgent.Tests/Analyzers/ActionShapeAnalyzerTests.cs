using System.Reflection;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Novior.MentorAgent.Analyzers;
using Novior.MentorAgent.Attributes;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Tests.Docs;
using Novior.MentorAgent.Tests.Rules;
using Xunit;

namespace Novior.MentorAgent.Tests.Analyzers;

/// <summary>
/// Story 1557 — MENTORAR001 (<c>scan.public-instance-declared</c>) and MENTORAR002 (<c>scan.concrete-classes</c>): a
/// <c>[MentorAction]</c> the scan never reads is a warning where it is written. Each code has a case that fires it and one
/// that does not, and on the fixtures of the rules the warnings fall exactly on the methods the real scan leaves out.
/// </summary>
public sealed class ActionShapeAnalyzerTests
{
    private static Task<IReadOnlyList<Diagnostic>> RunAsync(string source, bool referenceMentorAgent = true)
        => AnalyzerHarness.RunAsync(new ActionShapeAnalyzer(), source, referenceMentorAgent);

    [Fact]
    [Trait("Rule", "scan.public-instance-declared")]
    public async Task A_MentorAction_on_a_static_or_non_public_method_is_a_warning_on_its_attribute()
    {
        var diagnostics = await RunAsync("""
            using Novior.MentorAgent.Attributes;

            public interface IOrders { string Count(); }

            public class Orders : IOrders
            {
                [MentorAction(Description = "Lists the orders")]
                public string List() => "";

                [MentorAction(Description = "Static")]
                public static string Statistics() => "";

                [MentorAction(Description = "Internal")]
                internal string Archive() => "";

                [MentorAction(Description = "Protected")]
                protected string Rebuild() => "";

                [MentorAction(Description = "Protected internal")]
                protected internal string Merge() => "";

                [MentorAction(Description = "Private")]
                private string Purge() => "";

                [MentorAction(Description = "Counts the orders")]
                string IOrders.Count() => "";

                internal string CallPurge() => Purge();
            }
            """);

        diagnostics.Select(d => (d.Id, AnalyzerHarness.MethodOf(d))).Should().Equal(
            ("MENTORAR001", "Orders.Statistics"),
            ("MENTORAR001", "Orders.Archive"),
            ("MENTORAR001", "Orders.Rebuild"),
            ("MENTORAR001", "Orders.Merge"),
            ("MENTORAR001", "Orders.Purge"),
            ("MENTORAR001", "Orders.Count"));
        diagnostics.Should().OnlyContain(d => d.Severity == DiagnosticSeverity.Warning, "a warning, never an error");
        diagnostics.Select(d => d.GetMessage()).Should().Equal(
            "[MentorAction] on Orders.Statistics has no effect: the method is static. Only public instance methods declared on the class become actions (rule scan.public-instance-declared).",
            "[MentorAction] on Orders.Archive has no effect: the method is internal. Only public instance methods declared on the class become actions (rule scan.public-instance-declared).",
            "[MentorAction] on Orders.Rebuild has no effect: the method is protected. Only public instance methods declared on the class become actions (rule scan.public-instance-declared).",
            "[MentorAction] on Orders.Merge has no effect: the method is protected internal. Only public instance methods declared on the class become actions (rule scan.public-instance-declared).",
            "[MentorAction] on Orders.Purge has no effect: the method is private. Only public instance methods declared on the class become actions (rule scan.public-instance-declared).",
            "[MentorAction] on Orders.IOrders.Count has no effect: an explicit interface implementation is not public. Only public instance methods declared on the class become actions (rule scan.public-instance-declared).");
        diagnostics[0].Location.GetLineSpan().StartLinePosition.Line.Should().Be(9, "the warning is on the attribute, line 10");
        diagnostics[0].Descriptor.HelpLinkUri.Should().EndWith("/ACTION-RULES.md");
    }

    [Fact]
    [Trait("Rule", "scan.concrete-classes")]
    public async Task A_MentorAction_on_an_interface_a_struct_or_a_method_of_an_abstract_class_no_override_carries_is_a_warning()
    {
        var diagnostics = await RunAsync("""
            using Novior.MentorAgent.Attributes;

            public interface IShipping
            {
                [MentorAction(Description = "Ships an order")]
                string Ship();
            }

            public struct Totals
            {
                [MentorAction(Description = "Sums the orders")]
                public readonly string Sum() => "";
            }

            public record struct Point
            {
                [MentorAction(Description = "Moves the point")]
                public string Move() => "";
            }

            public abstract class Base
            {
                [MentorAction(Description = "Not virtual")]
                public string Fixed() => "";

                [MentorAction(Description = "Virtual")]
                public virtual string Open() => "";

                [MentorAction(Description = "Abstract")]
                public abstract string Must();
            }

            public abstract class Middle : Base
            {
                [MentorAction(Description = "A sealed override")]
                public sealed override string Open() => "";

                public override string Must() => "";
            }
            """);

        diagnostics.Select(d => (d.Id, AnalyzerHarness.MethodOf(d))).Should().Equal(
            ("MENTORAR002", "IShipping.Ship"),
            ("MENTORAR002", "Totals.Sum"),
            ("MENTORAR002", "Point.Move"),
            ("MENTORAR002", "Base.Fixed"),
            ("MENTORAR002", "Middle.Open"));
        diagnostics.Should().OnlyContain(d => d.Severity == DiagnosticSeverity.Warning);
        diagnostics.Select(d => d.GetMessage()).Should().Equal(
            "[MentorAction] on IShipping.Ship has no effect: IShipping is an interface. Only classes that are not abstract are read (rule scan.concrete-classes).",
            "[MentorAction] on Totals.Sum has no effect: Totals is a struct. Only classes that are not abstract are read (rule scan.concrete-classes).",
            "[MentorAction] on Point.Move has no effect: Point is a struct. Only classes that are not abstract are read (rule scan.concrete-classes).",
            "[MentorAction] on Base.Fixed has no effect: Base is abstract and no override can carry the method, so no class the scan reads declares it. Only classes that are not abstract are read (rule scan.concrete-classes).",
            "[MentorAction] on Middle.Open has no effect: Middle is abstract and no override can carry the method, so no class the scan reads declares it. Only classes that are not abstract are read (rule scan.concrete-classes).");
    }

    [Fact]
    [Trait("Rule", "scan.public-instance-declared")]
    [Trait("Rule", "scan.concrete-classes")]
    [Trait("Rule", "scan.override-keeps-action")]
    public async Task Methods_the_scan_reads_and_methods_an_override_carries_are_not_warned()
    {
        var diagnostics = await RunAsync("""
            using System.ComponentModel;
            using Novior.MentorAgent.Attributes;

            public class Orders
            {
                [MentorAction(Description = "Lists the orders")]
                public string List() => "";

                [MentorAction(Description = "Cancels an order", RequiresConfirmation = true)]
                public virtual string Cancel(int id) => "";

                // [Description] alone is not looked at: Microsoft.Extensions.AI reads it too, on functions that are not actions.
                [Description("A helper")]
                private static string Helper() => "";
            }

            public sealed record Invoices
            {
                [MentorAction(Description = "Lists the invoices")]
                public string List() => "";
            }

            public abstract class Base
            {
                [MentorAction(Description = "Virtual")]
                public virtual string Open() => "";

                [MentorAction(Description = "Abstract")]
                public abstract string Must();
            }

            public class Derived : Base
            {
                public override string Open() => "";

                [MentorAction(Description = "An override that can be overridden again")]
                public override string Must() => "";

                internal string CallHelper() => "";
            }
            """);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    [Trait("Rule", "scan.public-instance-declared")]
    public async Task An_attribute_of_the_same_name_in_another_namespace_or_a_project_without_MentorAgent_is_not_warned()
    {
        const string lookalike = """
            namespace Elsewhere
            {
                [System.AttributeUsage(System.AttributeTargets.Method)]
                public sealed class MentorActionAttribute : System.Attribute
                {
                    public string Description { get; set; } = "";
                }

                public class Jobs
                {
                    [MentorAction(Description = "Runs the jobs")]
                    public static void Run() { }
                }
            }
            """;

        (await RunAsync(lookalike)).Should().BeEmpty("the attribute is not Novior.MentorAgent's");
        (await RunAsync(lookalike, referenceMentorAgent: false)).Should().BeEmpty("a project without MentorAgent has nothing to check");
    }

    [Fact]
    [Trait("Rule", "scan.public-instance-declared")]
    [Trait("Rule", "scan.concrete-classes")]
    public async Task On_the_fixtures_of_the_rules_the_warnings_fall_exactly_on_the_marked_methods_the_scan_leaves_out()
    {
        var source = await File.ReadAllTextAsync(Path.Combine(RepoFiles.Root, "Novior.MentorAgent.Tests.Rules", "RuleFixtures.cs"));
        var warned = (await RunAsync(source)).Select(AnalyzerHarness.MethodOf).ToList();

        var result = new MentorDiscoveryService(
            Microsoft.Extensions.Options.Options.Create(new MentorOptions
            {
                AppName = "AnalyzerParity",
                ScanAssemblies = [typeof(MethodShapeActions).Assembly],
            }),
            NullLogger<MentorDiscoveryService>.Instance).Discover();
        var read = result.Level1Methods
            .Concat(result.Level2Agents.SelectMany(a => a.Methods))
            .Concat(result.Level3Teams.SelectMany(t => t.Members).SelectMany(m => m.Tools))
            .Select(m => $"{m.DeclaringType.Name}.{m.Method.Name}")
            .ToHashSet();

        // The methods with [MentorAction] written on them that the scan does not read. A team's own methods are left out by
        // the kind of their class (kind.one-per-class), not by their shape, so the teams are not counted.
        var leftOut = typeof(MethodShapeActions).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<MentorTeamAttribute>() is null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                          BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => m.IsDefined(typeof(MentorActionAttribute), inherit: false))
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}")
            .Where(name => !read.Contains(name))
            .ToList();

        leftOut.Should().BeEquivalentTo(
            ["AbstractRuleActions.ActionOnAbstractClass", "StructRuleActions.ActionOnStruct", "MethodShapeActions.StaticAction",
             "MethodShapeActions.InternalAction", "MethodShapeActions.ProtectedAction", "MethodShapeActions.PrivateAction"],
            "the fixtures hold one method for each shape the scan leaves out");
        warned.Should().BeEquivalentTo(leftOut, "a warning for every marked method the scan leaves out, and for no other");
    }
}
