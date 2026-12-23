using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Declarative;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Declarative;

/// <summary>
/// BUG-320 — a definition whose YAML aliases go round in a circle or stand for billions of nodes, or whose nodes are
/// nested thousands deep, is left out with its place, by each of the three ways in: a team file, the count of an agent's
/// tools, the rewriting of an agent's definition. Before, some of these texts ended the process (GHSA-r5w3-c3gf-w53h,
/// YamlDotNet before 18.1.2, for the first): on that code these tests do not fail, the test host crashes.
/// </summary>
public sealed class SafeYamlTests
{
    private const string Agent = "kind: Prompt\nname: shipping\ndescription: Ships.\ninstructions: |\n  You ship.\n";
    private const string Tools = "tools:\n  - kind: function\n    name: count_open_orders\n";
    private const string Team = "name: Review\ndescription: d\nmembers:\n  - role: A\n    instructions: B\n";

    /// <summary>Ten lines of nine aliases each: 9 to the 10th nodes, some 600 characters.</summary>
    private static string Lists() => "l0: &l0 [x, x, x, x, x, x, x, x, x]\n" + string.Concat(Enumerable.Range(1, 9)
        .Select(i => $"l{i}: &l{i} [{string.Join(", ", Enumerable.Repeat($"*l{i - 1}", 9))}]\n"));

    private static string Nested(int levels) => new string('[', levels) + new string(']', levels);

    /// <summary>What to add to a definition, and what is said of it: the line is the one after the definition's.</summary>
    public static TheoryData<string, string, int, string> Refused => new()
    {
        { "the advisory's: a list that holds itself, as a key", "? &a [*a]\n: value\n", 0, "column 7: the alias *a is inside its own anchor" },
        { "a mapping that holds itself, as a key", "? &a {b: *a}\n: value\n", 0, "column 10: the alias *a is inside its own anchor" },
        { "a list that holds itself, as a value", "extra: &a [*a]\n", 0, "column 12: the alias *a is inside its own anchor" },
        { "a mapping that holds itself, as a value", "extra: &a {b: *a}\n", 0, "column 15: the alias *a is inside its own anchor" },
        { "a circle of two", "a: &a [*b]\nb: &b [*a]\n", 0, "column 8: the alias *b comes before its anchor" },
        { "lists of lists of aliases", Lists(), 4, "the aliases up to here stand for more than 10000 nodes" },
        { "lists of lists of aliases, as a key", Lists() + "? [*l9]\n: value\n", 4, "the aliases up to here stand for more than 10000 nodes" },
        { "a list 100,000 deep", $"extra: {Nested(100_000)}\n", 0, "column 107: lists and mappings nested more than 100 deep" },
        { "a list 100,000 deep, a dash each", $"extra:\n  {string.Concat(Enumerable.Repeat("- ", 100_000))}x\n", 1, "column 201: lists and mappings nested more than 100 deep" },
    };

    /// <summary>Runs <paramref name="read"/> off the test's thread: a reading without end fails the test, not the run.</summary>
    private static Task<T> InTime<T>(Func<T> read) => Task.Run(read).WaitAsync(TimeSpan.FromSeconds(30));

    private static async Task<(MentorAgentSourceResult Result, TestLogCollector Logs)> LoadAgents(params string[] definitions)
    {
        var options = new MentorDeclarativeOptions();
        foreach (var definition in definitions) options.Definitions.Add(definition);
        var logs = new TestLogCollector();
        var factory = LoggerFactory.Create(b => b.AddProvider(new TestLoggerProvider(logs)));
        var tools = new List<AIFunction> { AIFunctionFactory.Create(() => "ok", name: "count_open_orders") };
        var result = await Task.Run(() => new DeclarativeAgentSource(options, factory, null)
            .LoadAsync(new MentorAgentSourceContext(new FakeChatClient(), tools), CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(30));
        return (result, logs);
    }

    private static MentorTeamSourceResult LoadTeams(params string[] definitions)
    {
        var options = new MentorDeclarativeOptions();
        foreach (var definition in definitions) options.TeamDefinitions.Add(definition);
        return new DeclarativeTeamSource(options, LoggerFactory.Create(_ => { }))
            .LoadAsync(new MentorTeamSourceContext()).GetAwaiter().GetResult();
    }

    [Theory]
    [Trait("Rule", "team.from-yaml")]
    [MemberData(nameof(Refused))]
    public async Task A_team_file_of_such_a_shape_is_left_out_with_their_place_and_the_others_load(
        string form, string added, int linesDown, string said)
    {
        var result = await InTime(() => LoadTeams(Team + added, Team));

        result.Teams.Should().ContainSingle(form);
        var rejection = result.Rejected.Should().ContainSingle(form).Subject;
        rejection.ReasonCode.Should().Be(MentorAgentRejectionReasons.InvalidDefinition, form);
        rejection.Detail.Should().StartWith($"line {6 + linesDown}, column ", form).And.Contain(said, form);
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task An_agent_definition_of_such_a_shape_is_left_out_with_their_place_and_the_others_load(
        string form, string added, int linesDown, string said)
    {
        var (result, _) = await LoadAgents(Agent + added, Agent + Tools);

        result.Agents.Should().ContainSingle(form);
        var rejection = result.Rejected.Should().ContainSingle(form).Subject;
        rejection.ReasonCode.Should().Be(MentorAgentRejectionReasons.InvalidDefinition, form);
        rejection.Detail.Should().StartWith($"line {6 + linesDown}, column ", form).And.Contain(said, form);
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task The_count_of_the_tools_and_the_rewriting_do_not_read_such_a_shape(
        string form, string added, int linesDown, string said)
    {
        _ = (linesDown, said);
        (await InTime(() => DeclarativeYaml.ToolsListed(Agent + added))).Should().BeNull(form);
        (await InTime(() => DeclarativeYaml.Rewrite(Agent + added))).Should().BeNull(form);
    }

    [Fact]
    [Trait("Rule", "team.from-yaml")]
    public void An_alias_to_a_node_written_before_it_is_read_in_a_team_file()
    {
        var team = DeclarativeTeamSource.Read(
            "name: Review\ndescription: &d Reads an order.\nmembers:\n" +
            "  - role: Clerk\n    instructions: *d\n    tools: &t [count_open_orders, get_order_status]\n" +
            "  - role: Approver\n    instructions: *d\n    tools: *t\n");

        team.Members.Should().HaveCount(2);
        team.Members.Should().OnlyContain(m => m.Instructions == "Reads an order.");
        team.Members[1].Tools.Should().Equal("count_open_orders", "get_order_status");
    }

    [Fact]
    public async Task An_alias_to_a_node_written_before_it_stays_in_an_agent_definition_rewritten()
    {
        // The list at its key's indentation is what makes the factory refuse the text as written (BUG-243).
        var yaml = Agent + "extra: &e [p, q]\nagain: *e\ntools:\n- kind: function\n  name: count_open_orders\n";

        DeclarativeYaml.ToolsListed(yaml).Should().Equal(new DeclarativeYaml.ToolEntry(1, "count_open_orders", true));
        DeclarativeYaml.Rewrite(yaml).Should().Contain("extra: &e [p, q]\nagain: *e\n");
        var (result, logs) = await LoadAgents(yaml);
        result.Rejected.Should().BeEmpty(logs.ExceptionText);
        result.Agents.Should().ContainSingle();
    }

    [Fact]
    public async Task A_text_that_only_looks_like_an_alias_does_not_keep_an_agent_out()
    {
        // *Ships* is an alias to YAML, with no anchor; the Agent Framework's reader takes it as the text it is.
        var (result, logs) = await LoadAgents(Agent.Replace("Ships.", "*Ships*", StringComparison.Ordinal) + Tools);

        result.Rejected.Should().BeEmpty(logs.ExceptionText);
        result.Agents.Should().ContainSingle();
    }

    [Fact]
    public void The_limit_counts_what_the_aliases_stand_for_and_the_anchors_are_those_of_their_document()
    {
        static string Repeated(int times) => $"a: &a [x]\nb: [{string.Join(", ", Enumerable.Repeat("*a", times))}]\n";   // two nodes each
        var most = SafeYaml.MaxRepeatedNodes / 2;

        FluentActions.Invoking(() => SafeYaml.Check(Repeated(most))).Should().NotThrow();
        FluentActions.Invoking(() => SafeYaml.Check(Repeated(most + 1))).Should().Throw<RefusedYamlException>();
        FluentActions.Invoking(() => SafeYaml.Check(string.Concat(Enumerable.Range(0, SafeYaml.MaxRepeatedNodes * 2).Select(i => $"k{i}: v\n"))))
            .Should().NotThrow("only what aliases repeat is counted, never the length of the text");
        FluentActions.Invoking(() => SafeYaml.Check("a: *x\n---\nb: &x [y]\n")).Should().NotThrow("another document's anchor");
        FluentActions.Invoking(() => SafeYaml.Check("a: &x [&x y, *x]\n")).Should().NotThrow("the inner node took the name");
    }

    [Fact]
    public async Task Nodes_as_deep_as_the_limit_are_read_and_one_more_is_not()
    {
        // The definition itself is the first level.
        var deepest = Agent + $"extra: {Nested(SafeYaml.MaxDepth - 1)}\n" + Tools;

        DeclarativeYaml.ToolsListed(deepest).Should().ContainSingle();
        FluentActions.Invoking(() => DeclarativeYaml.Rewrite(deepest)).Should().NotThrow();
        (await LoadAgents(deepest)).Result.Agents.Should().ContainSingle();
        FluentActions.Invoking(() => SafeYaml.Check(Agent + $"extra: {Nested(SafeYaml.MaxDepth)}\n")).Should().Throw<RefusedYamlException>();
    }

    [Fact]
    public async Task Nodes_too_deep_after_an_error_of_the_text_do_not_reach_the_factory()
    {
        // YamlDotNet's parser stops at the note; the Agent Framework's reader takes it as text, and went on down.
        var deep = Agent + "note: *n o\nextra:\n" + string.Concat(Enumerable.Range(1, 3_000).Select(i => new string(' ', i) + "a:\n"));

        var (result, _) = await LoadAgents(deep, Agent + "note: *n o\n" + Tools);

        result.Agents.Should().ContainSingle("the same error without the depth is the factory's to judge, as before");
        result.Rejected.Should().ContainSingle().Which.Detail.Should().Be("line 107, column 101: lists and mappings nested more than 100 deep");
    }

    [Fact]
    [Trait("Rule", "team.from-yaml")]
    public void A_list_left_open_before_a_key_leaves_out_its_own_team_only()
    {
        // BUG-321: YamlDotNet's scanner throws an InvalidOperationException for it, which left out every team written in YAML.
        const string open = "name: x\ntriggerOn: [review\nmembers: y\n";

        var result = LoadTeams(open, Team);

        result.Teams.Should().ContainSingle();
        result.Rejected.Should().ContainSingle().Which.Detail.Should().StartWith("line 2, column ").And.Contain("is not valid YAML");
        DeclarativeYaml.ToolsListed(open).Should().BeNull();
        DeclarativeYaml.Rewrite(open).Should().BeNull();
    }
}
