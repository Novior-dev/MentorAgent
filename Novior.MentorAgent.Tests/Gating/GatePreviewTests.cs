using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Core.Mcp;
using Novior.MentorAgent.Extensions;
using Novior.MentorAgent.Models;
using Novior.MentorAgent.Tests.App;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Gating;

/// <summary>
/// Story 1879 — <see cref="IMentorActionCatalog.EvaluateGateAsync"/> says what the gate would offer a user on a surface,
/// action by action and why, by the gate's own code: the same offer a turn of that user gives the model, with the
/// governor and the policies asked, and nothing run, heard or written. The user is described with its roles alone, as the
/// console's bridge describes it, and set as the user of no scope.
/// </summary>
[Trait("Rule", "gate.preview")]
public sealed class GatePreviewTests
{
    /// <summary>A server's tool as the MCP client gives it: without a method of its own, as the SDK's <c>McpClientTool</c>.</summary>
    private sealed class ServerTool(AIFunction inner) : DelegatingAIFunction(inner)
    {
        public override MethodInfo? UnderlyingMethod => null;
    }

    private static AITool Tool(string name, string description)
        => new ServerTool(AIFunctionFactory.Create(() => "done", name, description));

    /// <summary>A catalogue an application wrote before the member: it cannot evaluate.</summary>
    private sealed class HandWrittenCatalog : IMentorActionCatalog
    {
        public IReadOnlyList<MentorActionInfo> GetActions() => [];
    }

    private static MentorHostFixture Host(IMentorActionGovernor? governor = null, IMentorActionPolicy? policy = null,
        RecordingActionObserver? observer = null, MentorMcpServer[]? servers = null, FakeMcpSessionFactory? mcp = null)
        => MentorHostFixture.Create(o =>
        {
            o.MemoryAutoCapture = false;
            if (servers is not null) o.McpServers = servers;
        }, s =>
        {
            if (mcp is not null) s.AddSingleton<IMcpSessionFactory>(mcp);
            if (observer is not null) s.AddMentorActionObserver(observer);
            if (governor is not null) s.AddSingleton(governor);
            if (policy is not null) s.AddMentorActionPolicy(policy);
        });

    /// <summary>Nobody signed in, signed in with no role, a Manager, an Admin.</summary>
    public static TheoryData<string[]?> Users => new() { null, Array.Empty<string>(), new[] { "Manager" }, new[] { "Admin" } };

    /// <summary>
    /// Signs <c>ada</c> in with <paramref name="roles"/> for the turn, or nobody for null, and gives the principal the
    /// query describes her with: her roles alone, as the console's bridge builds one.
    /// </summary>
    private static ClaimsPrincipal? SignIn(MentorHostFixture host, string[]? roles)
    {
        if (roles is null)
        {
            host.Auth.SignOut();
            return null;
        }
        host.Auth.SignIn("ada", roles);
        return Principal(roles);
    }

    private static ClaimsPrincipal Principal(params string[] roles)
        => new(new ClaimsIdentity(roles.Select(r => new Claim(ClaimTypes.Role, r)), authenticationType: "Console"));

    private static async Task<MentorGateReport> EvaluateAsync(MentorHostFixture host, ClaimsPrincipal? user,
        MentorActionSurface surface = MentorActionSurface.InProcess)
    {
        var report = await host.Get<IMentorActionCatalog>().EvaluateGateAsync(new MentorGateQuery { User = user, Surface = surface });
        report.Should().NotBeNull("MentorAgent's catalogue evaluates the chat and the tasks from other agents");
        return report!;
    }

    private static IEnumerable<string> Offered(MentorGateReport report, MentorAgentKind kind)
        => report.Entries.Where(e => e.AgentKind == kind && e.Offered).Select(e => e.ToolName);

    private static MentorGateEntry Entry(MentorGateReport report, string tool, MentorAgentKind kind = MentorAgentKind.Coordinator)
        => report.Entries.Should().ContainSingle(e => e.ToolName == tool && e.AgentKind == kind).Subject;

    private static string Decision(MentorGateReport report, string tool, MentorAgentKind kind = MentorAgentKind.Coordinator)
    {
        var entry = Entry(report, tool, kind);
        return $"{entry.Outcome}/{entry.ReasonCode}";
    }

    /// <summary>The coordinator's actions, as the catalogue lists them: what the first request of a turn is compared on.</summary>
    private static HashSet<string> CoordinatorActions(MentorHostFixture host)
        => [.. host.Get<IMentorActionCatalog>().GetActions().Where(a => a.AgentKind == MentorAgentKind.Coordinator).Select(a => a.ToolName)];

    // ── The same offer as a turn ─────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Users))]
    public async Task The_coordinator_s_offer_is_the_one_a_turn_of_the_same_user_gives_the_model(string[]? roles)
    {
        await using var host = Host();
        var user = SignIn(host, roles);

        var report = await EvaluateAsync(host, user);
        (await host.RunTurnAsync("hello")).Should().BeNull();

        Offered(report, MentorAgentKind.Coordinator).Should().BeEquivalentTo(
            host.FirstToolsSent.Where(CoordinatorActions(host).Contains),
            "the evaluation offers what the gate offers, by its code");
        Decision(report, "archive_order").Should().Be("Denied/disabled");
        Decision(report, "cancel_order").Should().Be(roles switch
        {
            null        => "Denied/login-required",
            ["Manager"] => "ConfirmationRequested/operator",
            _           => "Denied/role-missing",
        });
        Decision(report, "count_open_orders").Should().Be("Allowed/allowed");
    }

    [Theory]
    [MemberData(nameof(Users))]
    public async Task With_a_governor_and_a_policy_the_offer_is_still_the_turn_s_and_each_entry_says_why(string[]? roles)
    {
        var governor = new TestActionGovernor
        {
            Enabled      = r => r.ToolName == "count_open_orders" ? false : null,
            Roles        = r => r.ToolName == "export_ledger" ? ["Manager"] : null,
            Confirmation = r => r.ToolName switch
            {
                "issue_refund"    => MentorConfirmationChoice.None,
                "show_order_card" => MentorConfirmationChoice.Required,
                _                 => MentorConfirmationChoice.Code,
            },
        };
        var policy = new TestActionPolicy { Allowed = r => r.ToolName != "mark_order_reviewed" };
        await using var host = Host(governor, policy);
        var user = SignIn(host, roles);

        var report = await EvaluateAsync(host, user);
        (await host.RunTurnAsync("hello")).Should().BeNull();

        Offered(report, MentorAgentKind.Coordinator).Should().BeEquivalentTo(
            host.FirstToolsSent.Where(CoordinatorActions(host).Contains));
        Decision(report, "count_open_orders").Should().Be("Denied/disabled");
        Decision(report, "mark_order_reviewed").Should().Be("Denied/not-authorized");
        Decision(report, "issue_refund").Should().Be("Allowed/allowed");
        Decision(report, "show_order_card").Should().Be("ConfirmationRequested/operator");
        Entry(report, "issue_refund").ConfirmationFromOutside.Should().BeTrue();
        Entry(report, "show_order_card").ConfirmationFromOutside.Should().BeTrue();

        var ledger = Entry(report, "export_ledger");
        ledger.RequiredRoles.Should().Equal("Manager");
        ledger.RolesFromOutside.Should().BeTrue();
        $"{ledger.Outcome}/{ledger.ReasonCode}".Should().Be(roles switch
        {
            null        => "Denied/login-required",
            ["Manager"] => "Allowed/allowed",
            _           => "Denied/role-missing",
        }, "the governor's roles decide, in place of the code's Admin");
    }

    [Fact]
    public async Task On_a_task_from_another_agent_an_action_that_asks_for_a_confirmation_is_offered_and_refused_at_the_call()
    {
        await using var host = Host();
        var manager = Principal("Manager");

        var chat = await EvaluateAsync(host, manager);
        var task = await EvaluateAsync(host, manager, MentorActionSurface.A2A);

        task.Surface.Should().Be(MentorActionSurface.A2A);
        Decision(chat, "cancel_order").Should().Be("ConfirmationRequested/operator");
        Decision(task, "cancel_order").Should().Be("Denied/nobody-to-confirm");
        Entry(task, "cancel_order").Offered.Should().BeTrue("the model is given it, and the gate refuses the call");
        Decision(task, "count_open_orders").Should().Be("Allowed/allowed");
    }

    [Fact]
    public async Task A_specialist_s_and_a_team_member_s_actions_are_evaluated_with_their_agent()
    {
        await using var host = Host();

        var nobody = await EvaluateAsync(host, user: null);
        var manager = await EvaluateAsync(host, Principal("Manager"));

        Decision(nobody, "cancel_shipment", MentorAgentKind.Specialist).Should().Be("Denied/login-required");
        Entry(nobody, "cancel_shipment", MentorAgentKind.Specialist).AgentName.Should().Be("ShippingAgent");
        Decision(manager, "cancel_shipment", MentorAgentKind.Specialist).Should().Be("ConfirmationRequested/operator");
        Decision(manager, "reroute_shipment", MentorAgentKind.Specialist).Should().Be("Denied/disabled");
        nobody.Entries.Should().Contain(e => e.AgentKind == MentorAgentKind.TeamMember && e.ToolName == "approve_budget_line"
                                             && e.ReasonCode == MentorActionReasons.LoginRequired);
    }

    // ── The tools of the consumed MCP servers ────────────────────────────────────

    [Fact]
    public async Task The_tools_of_the_consumed_MCP_servers_are_evaluated_with_their_server_and_the_governor_s_answers()
    {
        var factory = new FakeMcpSessionFactory();
        factory.Servers["tickets"] = (
            [Tool("list_tickets", "Lists the open tickets"), Tool("close_ticket", "Closes a ticket"), Tool("purge_tickets", "Deletes every ticket")],
            ["list_tickets"]);
        var governor = new TestActionGovernor
        {
            Enabled = r => r.Provenance == MentorActionProvenance.McpServer && r.ToolName == "close_ticket" ? false : null,
            Roles   = r => r.Provenance == MentorActionProvenance.McpServer && r.ToolName == "list_tickets" ? ["Support"] : null,
        };
        var server = new MentorMcpServer
        {
            Name         = "tickets",
            ServerUrl    = "http://127.0.0.1:59999/tickets",
            AllowedTools = ["list_tickets", "close_ticket"],
        };
        await using var host = Host(governor, servers: [server], mcp: factory);
        host.Auth.SignIn("ada", "Support");

        // A session connects to the server, and the catalogue knows its tools from then on.
        (await host.RunTurnAsync("hello")).Should().BeNull();
        var report = await EvaluateAsync(host, Principal("Support"));

        var mcpNames = new[] { "list_tickets", "close_ticket", "purge_tickets" };
        Offered(report, MentorAgentKind.Coordinator).Should().BeEquivalentTo(
            host.FirstToolsSent.Where(t => CoordinatorActions(host).Contains(t) || mcpNames.Contains(t)));

        var close = Entry(report, "close_ticket");
        (close.Provenance, close.ProvenanceName, close.Offered, $"{close.Outcome}/{close.ReasonCode}")
            .Should().Be((MentorActionProvenance.McpServer, "tickets", false, "Denied/disabled"));
        var list = Entry(report, "list_tickets");
        (list.Offered, list.RolesFromOutside).Should().Be((true, true));
        list.RequiredRoles.Should().Equal("Support");
        report.Entries.Should().NotContain(e => e.ToolName == "purge_tickets", "its server's AllowedTools leaves it out");

        governor.Seen.Where(r => r.IsPreview && r.ToolName == "close_ticket").Should().ContainSingle()
            .Which.Should().Match<MentorActionRequest>(r => r.ProvenanceName == "tickets" && r.Description == "Closes a ticket");

        // A task from another agent is given the servers' tools too.
        Decision(await EvaluateAsync(host, Principal("Support"), MentorActionSurface.A2A), "close_ticket").Should().Be("Denied/disabled");
    }

    // ── Nothing runs ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Nothing_runs_nobody_hears_of_it_and_the_caller_s_scope_keeps_its_own_user()
    {
        var observer = new RecordingActionObserver();
        var governor = new TestActionGovernor();
        var policy = new TestActionPolicy();
        await using var host = Host(governor, policy, observer);
        host.Auth.SignIn("ada");   // no role

        var report = await EvaluateAsync(host, Principal("Manager"));
        Decision(report, "cancel_order").Should().Be("ConfirmationRequested/operator");

        await host.Get<MentorActionDecisions>().FlushAsync();
        observer.Seen.Should().BeEmpty("nothing is decided at the gate");
        host.Chat!.Calls.Should().BeEmpty("no model is asked");
        host.Get<TestOrderService>().Invoked.Should().BeEmpty("no action runs");

        var questions = governor.Seen.Concat(governor.RolesSeen).Concat(governor.ConfirmationSeen).Concat(governor.DescriptionSeen)
            .Concat(policy.Seen.Select(s => s.Request)).ToList();
        questions.Should().NotBeEmpty().And.AllSatisfy(r =>
        {
            r.IsPreview.Should().BeTrue();
            r.Stage.Should().Be(MentorActionStage.Offer);
            r.SessionId.Should().BeNull();
            r.TurnId.Should().BeNull();
            r.Surface.Should().Be(MentorActionSurface.InProcess);
        });
        policy.Seen.Should().OnlyContain(s => s.Method == nameof(IMentorActionPolicy.IsAllowedAsync));

        // The caller's scope reads its own user: a turn there does not give ada the Manager's action, and asks as a turn.
        var asked = governor.Seen.Count;
        (await host.RunTurnAsync("hello")).Should().BeNull();
        host.FirstToolsSent.Should().NotContain("cancel_order").And.Contain("count_open_orders");
        governor.Seen.Skip(asked).Should().NotBeEmpty().And.OnlyContain(r => !r.IsPreview);
    }

    [Fact]
    public async Task A_governor_or_a_policy_that_fails_leaves_the_action_out_with_the_gate_s_reason()
    {
        var governor = new TestActionGovernor
        {
            Enabled = r => r.ToolName == "issue_refund" ? throw new InvalidOperationException("boom") : (bool?)null,
        };
        var policy = new TestActionPolicy
        {
            Allowed = r => r.ToolName == "show_order_card" ? throw new InvalidOperationException("boom") : true,
        };
        await using var host = Host(governor, policy);

        var report = await EvaluateAsync(host, Principal("Manager"));

        Decision(report, "issue_refund").Should().Be("PolicyFailed/governor-failed");
        Decision(report, "show_order_card").Should().Be("PolicyFailed/policy-exception");
        Entry(report, "issue_refund").Offered.Should().BeFalse();
        Entry(report, "show_order_card").Offered.Should().BeFalse();
        Decision(report, "count_open_orders").Should().Be("Allowed/allowed");
    }

    [Fact]
    public async Task The_agui_endpoint_is_evaluated_as_a_chat_like_the_sse_one()
    {
        // Story 1326: an AG-UI run is a person's chat, as /mentor/chat is: the same offer, the same decisions.
        await using var host = Host();

        var sse  = await EvaluateAsync(host, Principal("Manager"), MentorActionSurface.Sse);
        var agUi = await EvaluateAsync(host, Principal("Manager"), MentorActionSurface.AgUi);

        agUi.Surface.Should().Be(MentorActionSurface.AgUi);
        agUi.Entries.Select(e => $"{e.AgentKind}:{e.ToolName}:{e.Offered}:{e.Outcome}/{e.ReasonCode}").Should().Equal(
            sse.Entries.Select(e => $"{e.AgentKind}:{e.ToolName}:{e.Offered}:{e.Outcome}/{e.ReasonCode}"));
    }

    // ── What it cannot evaluate ──────────────────────────────────────────────────

    [Fact]
    public async Task A_catalogue_written_before_the_member_and_the_MCP_server_s_surface_give_no_report_and_a_report_says_what_it_leaves_out()
    {
        IMentorActionCatalog handWritten = new HandWrittenCatalog();
        (await handWritten.EvaluateGateAsync(new MentorGateQuery { Surface = MentorActionSurface.InProcess }))
            .Should().BeNull("null is \"cannot evaluate\", not \"nothing offered\"");

        await using var host = Host();
        (await host.Get<IMentorActionCatalog>().EvaluateGateAsync(new MentorGateQuery { Surface = MentorActionSurface.Mcp }))
            .Should().BeNull();

        var report = await EvaluateAsync(host, user: null, MentorActionSurface.Sse);
        report.NotEvaluated.Should().Equal(
            MentorGateNotEvaluated.PageActions,
            MentorGateNotEvaluated.ToolFilter,
            MentorGateNotEvaluated.CallPolicies,
            MentorGateNotEvaluated.Guardrails,
            MentorGateNotEvaluated.LibraryTools,
            MentorGateNotEvaluated.AgentSources,
            MentorGateNotEvaluated.AutoApproval);
        report.Entries.Should().NotContain(e => LibraryTools.Contains(e.ToolName), "nobody decides MentorAgent's own tools");
    }

    private static readonly string[] LibraryTools =
        ["navigate_to", "invoke_ui_action", "remember", "forget_all", "load_skill", "read_skill_resource", "route_to_specialist"];
}
