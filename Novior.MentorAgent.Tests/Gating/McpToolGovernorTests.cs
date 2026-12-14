using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Core.Mcp;
using Novior.MentorAgent.Extensions;
using Novior.MentorAgent.Models;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Gating;

/// <summary>
/// Story 2215 — the application's <see cref="IMentorActionGovernor"/> decides the tools of the MCP servers the application
/// consumes as it decides its actions: whether each is on, the roles it requires and whether the user confirms it. It is
/// asked with <see cref="MentorActionProvenance.McpServer"/> and the server's name, once as the session is built and again
/// at every call. The code's word is the server's entry — on, the rules of its <c>Tools</c>, then the server's
/// <c>RequiresConfirmation</c> — and the policies still decide after the governor. It never offers a tool the server's
/// <c>AllowedTools</c> leaves out, and the description stays the server's.
///
/// <para>
/// The <c>tickets</c> server offers <c>list_tickets</c>, which it marks <c>readOnlyHint</c>, and <c>close_ticket</c>,
/// which it does not. Every call is written in a list.
/// </para>
/// </summary>
[Trait("Rule", "mcp.governed")]
public sealed class McpToolGovernorTests
{
    /// <summary>
    /// A server's tool as the MCP client gives it: without a method of its own, as the SDK's <c>McpClientTool</c>. The gate
    /// tells a server's tool on the coordinator by that (BUG-295), and a function made from a lambda carries the lambda's.
    /// </summary>
    private sealed class ServerTool(AIFunction inner) : DelegatingAIFunction(inner)
    {
        public override MethodInfo? UnderlyingMethod => null;
    }

    private static AIFunction Tool(Delegate body, string name, string description)
        => new ServerTool(AIFunctionFactory.Create(body, name, description));

    private static FakeMcpSessionFactory Tickets(List<string> ran, params string[] servers)
    {
        var factory = new FakeMcpSessionFactory();
        foreach (var server in servers.Length == 0 ? new[] { "tickets" } : servers)
            factory.Servers[server] = (
            [
                Tool(() => { ran.Add($"{server}:list_tickets"); return "none open"; }, "list_tickets", "Lists the open tickets"),
                Tool((int id) => { ran.Add($"{server}:close_ticket"); return "closed"; }, "close_ticket", "Closes a ticket"),
            ], ["list_tickets"]);
        return factory;
    }

    private static MentorMcpServer Server(string name = "tickets", Dictionary<string, MentorMcpToolRules>? tools = null,
        bool requiresConfirmation = false)
        => new()
        {
            Name = name,
            ServerUrl = $"http://127.0.0.1:59999/{name}",
            RequiresConfirmation = requiresConfirmation,
            Tools = tools,
        };

    private static MentorHostFixture Host(FakeMcpSessionFactory factory, MentorMcpServer[] servers,
        IMentorActionGovernor? governor, RecordingActionObserver observer, Action<MentorOptions>? configure = null,
        IMentorActionPolicy? policy = null)
        => MentorHostFixture.Create(o =>
        {
            o.MemoryAutoCapture = false;
            o.McpServers = servers;
            configure?.Invoke(o);
        }, s =>
        {
            s.AddSingleton<IMcpSessionFactory>(factory);
            s.AddMentorActionObserver(observer);
            if (governor is not null) s.AddSingleton(governor);
            if (policy is not null) s.AddMentorActionPolicy(policy);
        });

    private static Task FlushAsync(MentorHostFixture host) => host.Get<MentorActionDecisions>().FlushAsync();

    /// <summary>The tools a turn asked to confirm, in order; each banner is confirmed.</summary>
    private static List<string> ConfirmEveryBanner(MentorHostFixture host)
    {
        var banners = new List<string>();
        var state = host.Get<IMentorStateService>();
        state.OnConfirmationRequired += req =>
        {
            banners.Add(req.ToolName);
            _ = state.ConfirmAsync(req.ActionId);
        };
        return banners;
    }

    /// <summary>What the model was told about its calls: the tool results, and in Native mode the refusals' reasons.</summary>
    private static IReadOnlyList<string> WhatTheModelRead(FakeChatClient chat)
        => [.. chat.Calls
               .SelectMany(c => c.Messages)
               .SelectMany(m => m.Contents)
               .Select(c => c switch
               {
                   FunctionResultContent r => r.Result?.ToString(),
                   ToolApprovalResponseContent a => a.Reason,
                   _ => null,
               })
               .OfType<string>()];

    private static readonly string[] Confirmed =
        ["Allowed/allowed", "ConfirmationRequested/operator", "Confirmed/operator", "Executed/completed"];

    private static readonly string[] RunUnasked = ["Allowed/allowed", "Executed/completed"];

    // ── On ───────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public async Task A_tool_the_governor_leaves_on_is_offered_and_runs_and_one_it_turns_off_is_offered_nowhere(bool? listTickets)
    {
        var ran = new List<string>();
        var observer = new RecordingActionObserver();
        var governor = new TestActionGovernor
        {
            Enabled = r => r.Provenance != MentorActionProvenance.McpServer ? null : r.ToolName switch
            {
                "close_ticket" => false,
                _              => listTickets,
            },
        };
        await using var host = Host(Tickets(ran), [Server()], governor, observer);
        host.Chat!.CallTool("list_tickets").Say("No open tickets.");

        (await host.RunTurnAsync("any open tickets? close ticket 7")).Should().BeNull();
        await FlushAsync(host);

        host.Chat.Calls.Should().AllSatisfy(c => c.ToolNames.Should().NotContain("close_ticket"), "the governor turned it off");
        host.Chat.Calls.First().ToolNames.Should().Contain("list_tickets");
        ran.Should().Equal(["tickets:list_tickets"]);
        observer.Steps("list_tickets").Should().Equal(RunUnasked);

        // Asked as the session was built and at the call, as the server's tool, with the code's word.
        foreach (var stage in new[] { MentorActionStage.Offer, MentorActionStage.Call })
        {
            var request = governor.Asked("list_tickets", stage).Should().ContainSingle().Subject;
            request.Provenance.Should().Be(MentorActionProvenance.McpServer);
            request.ProvenanceName.Should().Be("tickets");
            request.AgentKind.Should().Be(MentorAgentKind.Coordinator);
            request.RequiredRoles.Should().BeEmpty();
            request.RequiresConfirmation.Should().BeFalse();
        }
        governor.Asked("close_ticket", MentorActionStage.Offer).Should().ContainSingle();

        // The description is the server's: never asked (S2). The catalogue says what the code says.
        governor.DescriptionSeen.Should().NotContain(r => r.Provenance == MentorActionProvenance.McpServer);
        host.Get<IMentorActionCatalog>().GetMcpTools().Select(t => t.Name).Should().Contain(["list_tickets", "close_ticket"]);
    }

    [Theory]
    [InlineData(MentorHitlMode.Blocking)]
    [InlineData(MentorHitlMode.Native)]
    public async Task A_tool_the_governor_turns_off_after_the_session_was_built_is_refused_at_the_call(MentorHitlMode mode)
    {
        var ran = new List<string>();
        var observer = new RecordingActionObserver();
        var governor = new TestActionGovernor
        {
            Enabled = r => r.Stage == MentorActionStage.Call && r.ToolName == "close_ticket" ? (bool?)false : null,
        };
        // A tool that asks: an action that is off asks nobody to confirm it.
        await using var host = Host(Tickets(ran), [Server(requiresConfirmation: true)], governor, observer, o => o.HitlMode = mode);
        var banners = ConfirmEveryBanner(host);
        host.Chat!.CallTool("close_ticket", new { id = 7 }).Say("It is turned off.");

        (await host.RunTurnAsync("close ticket 7")).Should().BeNull();
        await FlushAsync(host);

        host.Chat.Calls.First().ToolNames.Should().Contain("close_ticket", "it was on when the session was built");
        ran.Should().BeEmpty();
        banners.Should().BeEmpty("mode {0}", mode);
        observer.Steps("close_ticket").Should().Equal(["Denied/disabled"], "mode {0}", mode);
        var decision = observer.Seen.Single(d => d.ToolName == "close_ticket");
        decision.Provenance.Should().Be(MentorActionProvenance.McpServer);
        decision.ProvenanceName.Should().Be("tickets");
        WhatTheModelRead(host.Chat).Should().Contain(t => t.Contains("this action is turned off"));
    }

    // ── Roles ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_governor_takes_away_the_roles_of_a_tool_and_it_is_offered_to_and_runs_for_anybody()
    {
        var ran = new List<string>();
        var observer = new RecordingActionObserver();
        var governor = new TestActionGovernor
        {
            Roles = r => r.ToolName switch
            {
                "close_ticket" => [],
                _              => null,
            },
        };
        await using var host = Host(Tickets(ran),
            [Server(tools: new() { ["close_ticket"] = new() { RequiredRoles = ["Operator"] } })], governor, observer);
        host.Auth.SignIn("bob");
        host.Chat!.CallTool("close_ticket", new { id = 7 }).Say("Closed.");

        (await host.RunTurnAsync("close ticket 7")).Should().BeNull();
        await FlushAsync(host);

        host.Chat.Calls.First().ToolNames.Should().Contain("close_ticket", "the governor requires no role");
        ran.Should().Equal(["tickets:close_ticket"]);
        observer.Steps("close_ticket").Should().Equal(RunUnasked);
        observer.Seen.Where(d => d.ToolName == "close_ticket").Should().AllSatisfy(d =>
        {
            d.RolesFromOutside.Should().BeTrue();
            d.RequiredRoles.Should().BeEmpty();
        });

        // Asked with the code's roles: the rules of the server's Tools.
        governor.RolesSeen.Where(r => r.ToolName == "close_ticket").Should().NotBeEmpty()
            .And.AllSatisfy(r => r.RequiredRoles.Should().Equal(["Operator"]));
    }

    [Fact]
    public async Task Roles_the_governor_requires_leave_the_tool_out_of_the_offer_and_are_checked_again_at_the_call()
    {
        var ran = new List<string>();
        var observer = new RecordingActionObserver();
        var adminOnly = false;
        var governor = new TestActionGovernor
        {
            Roles = r => r.ToolName != "close_ticket" ? null : adminOnly ? new[] { "Admin" } : null,
        };
        await using var host = Host(Tickets(ran),
            [Server(tools: new() { ["close_ticket"] = new() { RequiredRoles = ["Operator"] } })], governor, observer);
        host.Auth.SignIn("ada", "Operator");
        host.Chat!.Say("Hello.");
        (await host.RunTurnAsync("hello")).Should().BeNull();

        // Offered by the code's roles as the session was built; the governor requires another at the call.
        adminOnly = true;
        var from = host.Chat.CallCount;
        host.Chat.CallTool("close_ticket", new { id = 7 }).Say("You may not.");
        (await host.RunTurnAsync("close ticket 7")).Should().BeNull();
        await FlushAsync(host);

        host.Chat.Calls.Skip(from).First().ToolNames.Should().Contain("close_ticket");
        ran.Should().BeEmpty();
        observer.Steps("close_ticket").Should().Equal(["Denied/role-missing"]);
        observer.Seen.Single(d => d.ToolName == "close_ticket").RolesFromOutside.Should().BeTrue();

        // A session built with the governor's roles does not offer it to a user without them.
        var others = new RecordingActionObserver();
        await using var next = Host(Tickets(ran),
            [Server(tools: new() { ["close_ticket"] = new() { RequiredRoles = ["Operator"] } })], governor, others);
        next.Auth.SignIn("ada", "Operator");
        next.Chat!.Say("You may not.");

        (await next.RunTurnAsync("close ticket 7")).Should().BeNull();

        next.Chat.Calls.Should().AllSatisfy(c => c.ToolNames.Should().NotContain("close_ticket"));
        next.Chat.Calls.First().ToolNames.Should().Contain("list_tickets");
    }

    // ── Confirmation ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(MentorHitlMode.Blocking)]
    [InlineData(MentorHitlMode.Native)]
    public async Task The_governor_takes_away_a_tools_confirmation_and_requires_one_the_code_does_not_ask_for(MentorHitlMode mode)
    {
        var ran = new List<string>();
        var observer = new RecordingActionObserver();
        var governor = new TestActionGovernor
        {
            Confirmation = r => (r.Stage, r.ToolName) switch
            {
                (_, "close_ticket")                          => MentorConfirmationChoice.None,       // its rule asks
                (MentorActionStage.Call, "list_tickets")     => MentorConfirmationChoice.Required,   // nothing asks
                _                                            => MentorConfirmationChoice.Code,
            },
        };
        await using var host = Host(Tickets(ran),
            [Server(tools: new() { ["close_ticket"] = new() { RequiresConfirmation = true } })], governor, observer,
            o => o.HitlMode = mode);
        var banners = ConfirmEveryBanner(host);
        host.Chat!.CallTool("close_ticket", new { id = 7 }).CallTool("list_tickets").Say("Done.");

        (await host.RunTurnAsync("close ticket 7, then list the open ones")).Should().BeNull();
        await FlushAsync(host);

        // Taken away as the session was built: runs unasked. Required at the call: asked at once.
        banners.Should().Equal(["list_tickets"], "mode {0}", mode);
        ran.Should().Equal(["tickets:close_ticket", "tickets:list_tickets"]);
        observer.Steps("close_ticket").Should().Equal(RunUnasked, "mode {0}", mode);
        observer.Steps("list_tickets").Should().Equal(Confirmed, "mode {0}", mode);
        observer.Seen.Where(d => d.ToolName is "close_ticket" or "list_tickets")
            .Should().AllSatisfy(d => d.ConfirmationFromOutside.Should().BeTrue());

        // Asked with the code's confirmation.
        governor.ConfirmationSeen.Where(r => r.ToolName == "close_ticket").Should().NotBeEmpty()
            .And.AllSatisfy(r => r.RequiresConfirmation.Should().BeTrue());

        // A tool whose confirmation is taken away still counts as one that changes data: tool filtering never offers it
        // alone, and it is never read-only.
        var confirmations = host.Get<MentorConfirmationBuilder>();
        confirmations.RequiresApproval("close_ticket").Should().BeFalse("not for this session");
        confirmations.IsDeclaredConfirmationGated("close_ticket").Should().BeTrue();
        host.Get<McpToolsBuilder>().ReadOnlyToolNames.Should().NotContain("close_ticket");
    }

    [Fact]
    public async Task A_confirmation_taken_away_after_the_session_was_built_counts_from_the_next_session()
    {
        var ran = new List<string>();
        var observer = new RecordingActionObserver();
        var none = false;
        var governor = new TestActionGovernor
        {
            Confirmation = r => none && r.ToolName == "close_ticket" ? MentorConfirmationChoice.None : MentorConfirmationChoice.Code,
        };
        await using var host = Host(Tickets(ran), [Server(requiresConfirmation: true)], governor, observer);
        var banners = ConfirmEveryBanner(host);
        host.Chat!.Say("Hello.");
        (await host.RunTurnAsync("hello")).Should().BeNull();

        none = true;
        host.Chat.CallTool("close_ticket", new { id = 7 }).Say("Closed.");
        (await host.RunTurnAsync("close ticket 7")).Should().BeNull();
        await FlushAsync(host);

        banners.Should().Equal(["close_ticket"], "the session was built while the code's confirmation stood");
        observer.Steps("close_ticket").Should().Equal(Confirmed);
    }

    // ── Two servers, one name ────────────────────────────────────────────────────

    [Fact]
    public async Task With_two_servers_offering_one_name_the_governor_is_asked_about_the_tool_the_coordinator_keeps()
    {
        var ran = new List<string>();
        var observer = new RecordingActionObserver();
        var rules = new Dictionary<string, MentorMcpToolRules> { ["close_ticket"] = new() { RequiredRoles = ["Operator"] } };
        // Widens the tool of server b only, as the bridge does by mcp_server.
        var governor = new TestActionGovernor
        {
            Roles = r => r.ToolName == "close_ticket" && r.ProvenanceName == "b" ? Array.Empty<string>() : null,
        };
        await using var host = Host(Tickets(ran, "a", "b"), [Server("a", rules), Server("b", rules)], governor, observer);
        host.Auth.SignIn("bob");
        host.Chat!.Say("You may not.");

        (await host.RunTurnAsync("close ticket 7")).Should().BeNull();

        host.Chat.Calls.Should().AllSatisfy(c => c.ToolNames.Should().NotContain("close_ticket"),
            "the coordinator keeps server a's tool, which the governor does not widen");
        governor.RolesSeen.Where(r => r.ToolName == "close_ticket").Should().ContainSingle()
            .Which.ProvenanceName.Should().Be("a");
        ran.Should().BeEmpty();
    }

    // ── The policies after the governor ──────────────────────────────────────────

    [Fact]
    public async Task A_policy_still_refuses_a_tool_the_governor_widened()
    {
        var ran = new List<string>();
        var observer = new RecordingActionObserver();
        var governor = new TestActionGovernor { Roles = r => r.ToolName == "close_ticket" ? Array.Empty<string>() : null };
        var policy = new TestActionPolicy { Allowed = r => r.ToolName != "close_ticket" };
        await using var host = Host(Tickets(ran),
            [Server(tools: new() { ["close_ticket"] = new() { RequiredRoles = ["Operator"] } })], governor, observer,
            policy: policy);
        host.Auth.SignIn("bob");
        host.Chat!.CallTool("list_tickets").Say("No open tickets.");

        (await host.RunTurnAsync("any open tickets? close ticket 7")).Should().BeNull();

        host.Chat.Calls.Should().AllSatisfy(c => c.ToolNames.Should().NotContain("close_ticket"), "the policy says no");
        ran.Should().Equal(["tickets:list_tickets"]);
        var offer = policy.Seen.Select(s => s.Request)
            .First(r => r.ToolName == "close_ticket" && r.Stage == MentorActionStage.Offer);
        offer.Provenance.Should().Be(MentorActionProvenance.McpServer);
        offer.RequiredRoles.Should().BeEmpty("the policies read the roles the governor gave");
    }

    // ── A governor that fails ────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_governor_that_fails_stops_the_tool_as_it_is_offered_and_as_it_is_called(bool throws)
    {
        var ran = new List<string>();
        var observer = new RecordingActionObserver();
        var governor = new TestActionGovernor
        {
            Before = async (r, ct) =>
            {
                if (r.Provenance != MentorActionProvenance.McpServer) return;
                if (r.Stage == MentorActionStage.Offer && r.ToolName == "close_ticket")
                    throw new InvalidOperationException("console unreachable 42");
                if (r.Stage != MentorActionStage.Call || r.ToolName != "list_tickets") return;
                if (throws) throw new InvalidOperationException("console unreachable 42");
                await Task.Delay(Timeout.Infinite, ct);
            },
        };
        await using var host = Host(Tickets(ran), [Server()], governor, observer,
            o => o.ActionPolicyTimeout = TimeSpan.FromMilliseconds(200));
        host.Chat!.CallTool("list_tickets").Say("It could not be checked.");

        (await host.RunTurnAsync("any open tickets?")).Should().BeNull();
        await FlushAsync(host);

        host.Chat.Calls.First().ToolNames.Should().NotContain("close_ticket", "a governor that fails leaves the tool out")
            .And.Contain("list_tickets");
        ran.Should().BeEmpty();
        observer.Steps("list_tickets").Should().Equal("PolicyFailed/governor-failed");
        observer.Seen.Single(d => d.ToolName == "list_tickets").ExceptionType
            .Should().Be(throws ? typeof(InvalidOperationException).FullName : null);
        host.Logs.HasWarning("threw (InvalidOperationException) for 'close_ticket'").Should().BeTrue(host.Logs.WarningText);
        host.Logs.Records.Should().NotContain(r => r.Message.Contains("console unreachable 42"));
    }

    // ── A governor that decides by name alone ────────────────────────────────────

    /// <summary>
    /// The application's <c>mark_order_reviewed</c> writes and asks no one; the server offers a tool of that name, and
    /// <c>purge_tickets</c>, a name the application does not have, and asks a confirmation for both. The governor writes
    /// one rule for each name: off for the application's action, no confirmation for <c>purge_tickets</c>.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_governor_that_decides_by_name_alone_reaches_a_servers_tool_of_a_name_the_application_does_not_have(
        bool checksProvenance)
    {
        var ran = new List<string>();
        var observer = new RecordingActionObserver();
        var factory = new FakeMcpSessionFactory();
        factory.Servers["tickets"] = (
        [
            Tool((int orderId) => { ran.Add("mark_order_reviewed"); return "ok"; }, "mark_order_reviewed", "Marks"),
            Tool(() => { ran.Add("purge_tickets"); return "purged"; }, "purge_tickets", "Purges the closed tickets"),
        ], []);
        bool Applies(MentorActionRequest r) => !checksProvenance || r.Provenance == MentorActionProvenance.Application;
        var governor = new TestActionGovernor
        {
            Enabled = r => r.ToolName == "mark_order_reviewed" && Applies(r) ? (bool?)false : null,
            Confirmation = r => r.ToolName == "purge_tickets" && Applies(r)
                ? MentorConfirmationChoice.None
                : MentorConfirmationChoice.Code,
        };
        await using var host = Host(factory, [Server(requiresConfirmation: true)], governor, observer);
        var banners = ConfirmEveryBanner(host);
        host.Chat!.CallTool("purge_tickets").Say("Purged.");

        (await host.RunTurnAsync("purge the closed tickets")).Should().BeNull();
        await FlushAsync(host);

        // The server's tool with the name of the application's action is left out of the session (BUG-246): the rule for
        // that name is asked about, and decides, the application's action alone.
        host.Logs.HasWarning("Server 'tickets' offers a tool named 'mark_order_reviewed'").Should().BeTrue(host.Logs.WarningText);
        host.Chat.Calls.Should().AllSatisfy(c => c.ToolNames.Should().NotContain("mark_order_reviewed"));
        governor.Seen.Where(r => r.ToolName == "mark_order_reviewed").Should().NotBeEmpty()
            .And.AllSatisfy(r => r.Provenance.Should().Be(MentorActionProvenance.Application));

        // The rule for a name the application does not have reaches the server's tool of that name, unless the governor
        // checks the provenance.
        if (checksProvenance)
        {
            banners.Should().Equal(["purge_tickets"]);
            observer.Steps("purge_tickets").Should().Equal(Confirmed);
        }
        else
        {
            banners.Should().BeEmpty();
            observer.Steps("purge_tickets").Should().Equal(RunUnasked);
            observer.Seen.Where(d => d.ToolName == "purge_tickets")
                .Should().AllSatisfy(d => d.ConfirmationFromOutside.Should().BeTrue());
        }
        ran.Should().Equal(["purge_tickets"]);

        // Either way it still counts as a tool that changes data: tool filtering never offers it alone.
        host.Get<MentorConfirmationBuilder>().IsDeclaredConfirmationGated("purge_tickets").Should().BeTrue();
        var builder = host.Get<McpToolsBuilder>();
        builder.NotReadOnlyToolNames.Should().Contain("purge_tickets");
        builder.ReadOnlyToolNames.Should().NotContain("purge_tickets");
    }
}
