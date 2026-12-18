using System.Globalization;
using System.Reflection;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Novior.MentorAgent.Analyzers;
using Novior.MentorAgent.Attributes;
using Novior.MentorAgent.Tests.Docs;
using Xunit;

namespace Novior.MentorAgent.Tests.Analyzers;

/// <summary>
/// Story 1557 — MENTORAR004 (<c>kind.team-needs-members</c>) and MENTORAR005 (<c>kind.one-per-class</c>): the kind of a
/// class, checked where its attributes are written. The same code is then scanned for real, and the warnings agree with
/// what the scan builds.
/// </summary>
public sealed class ClassKindAnalyzerTests
{
    private const string Kinds = """
        using Novior.MentorAgent.Attributes;

        [MentorTeam(Name = "Empty", Description = "No members")]
        public class EmptyTeam
        {
            public object? Reviewer { get; set; }
        }

        [MentorTeam(Name = "Hidden", Description = "A member that is not public")]
        public class HiddenMemberTeam
        {
            [TeamMember(Role = "Reviewer", Instructions = "Review the request.")]
            internal object? Reviewer { get; set; }
        }

        [MentorTeam(Name = "Review", Description = "A team with a member")]
        public class ReviewTeam
        {
            [TeamMember(Role = "Reviewer", Instructions = "Review the request.")]
            public object? Reviewer { get; set; }
        }

        public class TeamBase
        {
            [TeamMember(Role = "Writer", Instructions = "Write the answer.")]
            public object? Writer { get; set; }
        }

        [MentorTeam(Name = "Inherited", Description = "Members from the base class")]
        public class InheritedTeam : TeamBase { }

        [MentorTeam(Name = "Abstract", Description = "Never read: the class is abstract")]
        public abstract class AbstractTeam { }

        [MentorTeam(Name = "Team and agent", Description = "A team and an agent")]
        [MentorAgent(Name = "Agent under team", Description = "Never built: the team wins")]
        public class TeamAndAgent
        {
            [TeamMember(Role = "Reviewer", Instructions = "Review the request.")]
            public object? Reviewer { get; set; }
        }

        [MentorAgent(Name = "Agent over skill", Description = "An agent and a skill")]
        [MentorSkill(Name = "skill-under-agent", Description = "Its methods go to the agent")]
        public class AgentAndSkill
        {
            [MentorAction(Description = "Runs the job")]
            public string RunJob() => "";
        }

        [MentorSkill(Name = "skill-of-all", Description = "All three kinds")]
        [MentorAgent(Name = "Agent of all", Description = "All three kinds")]
        [MentorTeam(Name = "Team of all", Description = "All three kinds")]
        public class AllThree
        {
            [TeamMember(Role = "Reviewer", Instructions = "Review the request.")]
            public object? Reviewer { get; set; }
        }

        [MentorPage(Url = "/orders", Name = "Orders")]
        [MentorAgent(Name = "Page agent", Description = "A page is separate")]
        public class PageAgent
        {
            [MentorAction(Description = "Lists the orders")]
            public string ListOrders() => "";
        }

        [MentorSkill(Name = "skill-only", Description = "One kind")]
        public class SkillOnly { }
        """;

    private static Task<IReadOnlyList<Diagnostic>> RunAsync(string source, bool referenceMentorAgent = true)
        => AnalyzerHarness.RunAsync(new ClassKindAnalyzer(), source, referenceMentorAgent);

    private static string Text(Diagnostic diagnostic)
        => diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan);

    [Fact]
    [Trait("Rule", "kind.team-needs-members")]
    public async Task A_team_with_no_public_member_property_is_a_warning_on_its_attribute()
    {
        var diagnostics = (await RunAsync(Kinds)).Where(d => d.Id == "MENTORAR004").ToList();

        diagnostics.Select(AnalyzerHarness.TypeOf).Should().Equal("EmptyTeam", "HiddenMemberTeam");
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Be(
            "[MentorTeam] on EmptyTeam has no effect: the class has no public property with [TeamMember]. The team is " +
            "left out when the application starts (rule kind.team-needs-members).");
        Text(diagnostics[0]).Should().StartWith("MentorTeam(", "the warning is on the attribute");
        diagnostics.Should().OnlyContain(d => d.Severity == DiagnosticSeverity.Warning
                                              && d.Descriptor.HelpLinkUri.EndsWith("/ACTION-RULES.md", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Rule", "kind.one-per-class")]
    public async Task A_class_of_more_than_one_kind_is_a_warning_naming_the_kind_it_is()
    {
        var diagnostics = (await RunAsync(Kinds)).Where(d => d.Id == "MENTORAR005").ToList();

        const string order = "a class is of one kind only. In the order [MentorTeam], [MentorAgent], [MentorSkill], it is";
        diagnostics.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).Should().Equal(
            $"TeamAndAgent is marked [MentorTeam] and [MentorAgent]: {order} a team (rule kind.one-per-class).",
            $"AgentAndSkill is marked [MentorAgent] and [MentorSkill]: {order} an agent (rule kind.one-per-class).",
            $"AllThree is marked [MentorTeam], [MentorAgent] and [MentorSkill]: {order} a team (rule kind.one-per-class).");
        diagnostics.Select(Text).Should().Equal(["TeamAndAgent", "AgentAndSkill", "AllThree"], "the warning is on the class name");
        diagnostics.Should().OnlyContain(d => d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    [Trait("Rule", "kind.team-needs-members")]
    [Trait("Rule", "kind.one-per-class")]
    public async Task A_team_with_members_a_class_of_one_kind_and_a_class_the_scan_does_not_read_give_no_warning()
    {
        (await RunAsync(Kinds)).Select(AnalyzerHarness.TypeOf).Should().NotContain(
            ["ReviewTeam", "InheritedTeam", "AbstractTeam", "TeamBase", "PageAgent", "SkillOnly"],
            "a member inherited counts, a page is separate, and an abstract class is never read");

        const string lookalike = """
            namespace Shop
            {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class MentorTeamAttribute : System.Attribute { }

                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class MentorAgentAttribute : System.Attribute { }

                [MentorTeam]
                [MentorAgent]
                public class Crew { }
            }
            """;
        (await RunAsync(lookalike)).Should().BeEmpty("the attributes are not Novior.MentorAgent's");
        (await RunAsync(lookalike, referenceMentorAgent: false)).Should().BeEmpty("a project without MentorAgent has nothing to check");
    }

    [Fact]
    [Trait("Rule", "kind.team-needs-members")]
    [Trait("Rule", "kind.one-per-class")]
    public async Task The_warnings_agree_with_what_the_scan_builds_when_the_application_starts()
    {
        var diagnostics = await RunAsync(Kinds);
        var assembly = AnalyzerHarness.Load(Kinds);
        var result = AnalyzerHarness.Discover(assembly);
        var teams = result.Level3Teams.Select(t => t.Type?.Name).OfType<string>().ToHashSet();
        var agents = result.Level2Agents.Select(a => a.Type?.Name).OfType<string>().ToHashSet();

        // kind.team-needs-members: the teams the scan leaves out are the ones warned about.
        var leftOut = assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && t.GetCustomAttribute<MentorTeamAttribute>() is not null)
            .Select(t => t.Name)
            .Where(name => !teams.Contains(name));
        leftOut.Should().BeEquivalentTo(diagnostics.Where(d => d.Id == "MENTORAR004").Select(AnalyzerHarness.TypeOf));

        // kind.one-per-class: a class the warning calls a team is a team; one it calls an agent is an agent.
        var kinds = diagnostics.Where(d => d.Id == "MENTORAR005").ToList();
        kinds.Should().HaveCount(3);
        foreach (var diagnostic in kinds)
        {
            var name = AnalyzerHarness.TypeOf(diagnostic);
            var isTeam = diagnostic.GetMessage(CultureInfo.InvariantCulture).EndsWith(" a team (rule kind.one-per-class).", StringComparison.Ordinal);
            teams.Contains(name).Should().Be(isTeam, $"{name} is read as the warning says");
            agents.Contains(name).Should().Be(!isTeam, $"{name} is read as the warning says");
        }
        result.Level1Methods.Select(m => m.DeclaringType.Name).Should().NotContain("AgentAndSkill",
            "the methods of an agent that is also a skill are the agent's, not the coordinator's");
    }

    [Fact]
    [Trait("Rule", "kind.one-per-class")]
    public async Task On_the_fixtures_of_the_rules_the_classes_of_two_kinds_are_warned_and_the_page_is_not()
    {
        var source = await File.ReadAllTextAsync(Path.Combine(RepoFiles.Root, "Novior.MentorAgent.Tests.Rules", "RuleFixtures.cs"));
        var diagnostics = await RunAsync(source);

        diagnostics.Where(d => d.Id == "MENTORAR005").Select(AnalyzerHarness.TypeOf)
            .Should().Equal("TeamAndAgentClass", "AgentAndSkillClass");
        diagnostics.Where(d => d.Id == "MENTORAR004").Should().BeEmpty("the team of the fixtures has a member");
    }
}
