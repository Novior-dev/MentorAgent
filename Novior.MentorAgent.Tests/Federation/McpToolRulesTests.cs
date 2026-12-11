using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Core.Mcp;
using Novior.MentorAgent.Extensions;
using Novior.MentorAgent.Middleware;
using Novior.MentorAgent.Models;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Federation;

/// <summary>
/// Story 760 — the rules of one tool of an MCP server the application consumes (<see cref="MentorMcpServer.Tools"/>):
/// the roles it requires, whether the user confirms it, whether it only reads. Each rule left null follows the server, so
/// a server without <c>Tools</c> behaves as in 1.5.0; the action policies decide such a tool as any other of the server's.
/// </summary>
[Trait("Rule", "mcp.tool-rules")]
public sealed class McpToolRulesTests
{
    /// <summary>
    /// A weather server: <c>get_forecast</c> and <c>get_alerts</c> it marks <c>readOnlyHint</c>, <c>delete_alert</c> it
    /// does not. Every call is written in <paramref name="ran"/>.
    /// </summary>
    private static FakeMcpSessionFactory WeatherFactory(List<string> ran)
    {
        var factory = new FakeMcpSessionFactory();
        factory.Servers["weather"] = (
        [
            AIFunctionFactory.Create((string city) => { ran.Add("get_forecast"); return "sunny"; }, "get_forecast", "Gives the forecast for a city"),
            AIFunctionFactory.Create(() => { ran.Add("get_alerts"); return "none"; }, "get_alerts", "Lists the weather alerts"),
            AIFunctionFactory.Create((int id) => { ran.Add("delete_alert"); return "deleted"; }, "delete_alert", "Deletes a weather alert"),
        ], ["get_forecast", "get_alerts"]);
        return factory;
    }

    private static MentorMcpServer Weather(Dictionary<string, MentorMcpToolRules>? tools = null,
        bool requiresConfirmation = false, string[]? allowedTools = null)
        => new()
        {
            Name = "weather",
            ServerUrl = "http://127.0.0.1:59999/weather",
            RequiresConfirmation = requiresConfirmation,
            AllowedTools = allowedTools,
            Tools = tools,
        };

    private static MentorHostFixture Host(FakeMcpSessionFactory factory, MentorMcpServer server,
        Action<MentorOptions>? configure = null, Action<IServiceCollection>? services = null)
        => MentorHostFixture.Create(o =>
        {
            o.MemoryAutoCapture = false;
            o.McpServers = [server];
            configure?.Invoke(o);
        }, s =>
        {
            s.AddSingleton<IMcpSessionFactory>(factory);
            services?.Invoke(s);
        });

    // ── Roles ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_tool_with_roles_is_not_offered_to_a_user_without_one_and_the_servers_other_tools_are()
    {
        var ran = new List<string>();
        await using var host = Host(WeatherFactory(ran),
            Weather(new() { ["get_forecast"] = new() { RequiredRoles = ["Operator"] } }));
        host.Auth.SignIn("bob");
        host.Chat!.CallTool("get_alerts").Say("No alerts.");

        (await host.RunTurnAsync("any alerts? and the forecast for Rome")).Should().BeNull();

        host.Chat.Calls.Should().AllSatisfy(c => c.ToolNames.Should().NotContain("get_forecast"));
        host.Chat.Calls.First().ToolNames.Should().Contain(["get_alerts", "delete_alert"], "the server's other tools require no role");
        ran.Should().Equal(["get_alerts"]);

        // The call is checked again when it arrives, by the same rule as the offer.
        var gate = host.Get<MentorAgentUIMiddleware>();
        (await gate.CheckRolesAsync("get_forecast", CancellationToken.None)).Allowed.Should().BeFalse();
        (await gate.CheckRolesAsync("get_alerts", CancellationToken.None)).Allowed.Should().BeTrue();
    }

    [Fact]
    public async Task A_tool_with_roles_is_offered_to_and_runs_for_a_user_who_holds_one()
    {
        var ran = new List<string>();
        await using var host = Host(WeatherFactory(ran),
            Weather(new() { ["get_forecast"] = new() { RequiredRoles = ["Auditor", "Operator"] } }));
        host.Auth.SignIn("ada", "Operator");
        host.Chat!.CallTool("get_forecast", new { city = "Rome" }).Say("Sunny.");

        (await host.RunTurnAsync("the forecast for Rome")).Should().BeNull();

        host.Chat.Calls.First().ToolNames.Should().Contain("get_forecast", "one of the roles is enough");
        ran.Should().Equal(["get_forecast"]);
        (await host.Get<MentorAgentUIMiddleware>().CheckRolesAsync("get_forecast", CancellationToken.None)).Allowed
            .Should().BeTrue();
    }

    // ── Confirmation ───────────────────────────────────────────────────────────

    [Fact]
    public async Task A_tools_confirmation_decides_for_that_tool_alone_either_way()
    {
        var ran = new List<string>();

        // A server without confirmation, one tool that asks.
        await using (var host = Host(WeatherFactory(ran),
                         Weather(new() { ["delete_alert"] = new() { RequiresConfirmation = true } })))
        {
            host.Chat!.Say("ok");
            await host.RunTurnAsync("hello");

            var confirmations = host.Get<MentorConfirmationBuilder>();
            confirmations.RequiresApproval("delete_alert").Should().BeTrue("its rule asks");
            confirmations.RequiresApproval("get_alerts").Should().BeFalse("the server does not");
        }

        // A server that asks, one tool that does not.
        await using (var host = Host(WeatherFactory(ran),
                         Weather(new() { ["get_forecast"] = new() { RequiresConfirmation = false } }, requiresConfirmation: true)))
        {
            host.Chat!.Say("ok");
            await host.RunTurnAsync("hello");

            var confirmations = host.Get<MentorConfirmationBuilder>();
            confirmations.RequiresApproval("get_forecast").Should().BeFalse("its rule takes the server's confirmation away");
            confirmations.RequiresApproval("get_alerts").Should().BeTrue("the server's other tools still ask");
            confirmations.RequiresApproval("delete_alert").Should().BeTrue("the server's other tools still ask");
        }
    }

    // ── Read-only ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_applications_word_on_reading_wins_over_the_servers_hint_and_a_confirmation_voids_it()
    {
        var ran = new List<string>();
        await using var host = Host(WeatherFactory(ran), Weather(new()
        {
            ["get_alerts"] = new() { ReadOnly = false },                                // hinted, said to write
            ["delete_alert"] = new() { ReadOnly = true },                               // not hinted, said to read
            ["get_forecast"] = new() { ReadOnly = true, RequiresConfirmation = true },  // a confirmation voids the claim
        }));
        host.Chat!.Say("ok");

        await host.RunTurnAsync("hello");

        var builder = host.Get<McpToolsBuilder>();
        builder.ReadOnlyToolNames.Should().BeEquivalentTo(["delete_alert"]);
        builder.NotReadOnlyToolNames.Should().BeEquivalentTo(["get_alerts", "get_forecast"]);
    }

    // ── Names ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_rule_is_found_ignoring_case_and_one_for_a_tool_the_server_does_not_offer_is_a_warning()
    {
        var ran = new List<string>();
        await using var host = Host(WeatherFactory(ran), Weather(new()
        {
            ["GET_FORECAST"] = new() { RequiredRoles = ["Operator"] },
            ["get_radar"] = new() { RequiredRoles = ["Operator"] },     // not on the server
            ["delete_alert"] = new() { RequiredRoles = ["Operator"] },  // left out by AllowedTools
        }, allowedTools: ["get_forecast", "get_alerts"]));
        host.Chat!.Say("ok");

        await host.RunTurnAsync("hello");

        host.Get<McpToolsBuilder>().RolesOfTool.Should().BeEquivalentTo(
            new Dictionary<string, string[]> { ["get_forecast"] = ["Operator"] });
        host.Logs.HasWarning("Server 'weather' has rules for a tool named 'get_radar'").Should().BeTrue(host.Logs.WarningText);
        host.Logs.HasWarning("Server 'weather' has rules for a tool named 'delete_alert'").Should().BeTrue(host.Logs.WarningText);
        host.Logs.HasWarning("a tool named 'GET_FORECAST'").Should().BeFalse("its rules apply to get_forecast");
    }

    [Fact]
    public async Task The_rules_bind_from_configuration_as_from_code()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MentorAgent:McpServers:0:Name"] = "weather",
                ["MentorAgent:McpServers:0:ServerUrl"] = "http://127.0.0.1:59999/weather",
                ["MentorAgent:McpServers:0:Tools:get_forecast:RequiredRoles:0"] = "Operator",
                ["MentorAgent:McpServers:0:Tools:get_alerts:ReadOnly"] = "false",
                ["MentorAgent:McpServers:0:Tools:delete_alert:RequiresConfirmation"] = "true",
            })
            .Build();
        var ran = new List<string>();
        await using var host = MentorHostFixture.Create(o =>
        {
            o.MemoryAutoCapture = false;
            configuration.GetSection("MentorAgent").Bind(o);
        }, s => s.AddSingleton<IMcpSessionFactory>(WeatherFactory(ran)));
        host.Chat!.Say("ok");

        await host.RunTurnAsync("hello");

        var builder = host.Get<McpToolsBuilder>();
        builder.RolesOfTool.Should().BeEquivalentTo(new Dictionary<string, string[]> { ["get_forecast"] = ["Operator"] });
        builder.NotReadOnlyToolNames.Should().Contain(["get_alerts", "delete_alert"]);
        host.Get<MentorConfirmationBuilder>().RequiresApproval("delete_alert").Should().BeTrue();
        host.Get<MentorConfirmationBuilder>().RequiresApproval("get_forecast").Should().BeFalse();
    }

    // ── Startup ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("case", "two entries in Tools for the tool 'Get_Forecast'")]
    [InlineData("name", "has an entry in Tools with no tool name")]
    [InlineData("role", "tool 'get_forecast': RequiredRoles has an empty role")]
    public async Task Rules_that_would_decide_something_else_than_written_stop_the_application_at_startup(string which, string message)
    {
        // The binder builds a map that minds case: "get_forecast" and "Get_Forecast" are two entries there.
        var tools = new Dictionary<string, MentorMcpToolRules>(StringComparer.Ordinal)
        {
            ["get_forecast"] = new() { RequiredRoles = which == "role" ? ["Operator", " "] : ["Operator"] },
        };
        if (which == "case") tools["Get_Forecast"] = new() { ReadOnly = true };
        if (which == "name") tools[""] = new() { ReadOnly = true };
        await using var host = Host(WeatherFactory([]), Weather(tools));

        var read = () => host.Get<IOptions<MentorOptions>>().Value;

        read.Should().Throw<InvalidOperationException>().WithMessage($"*server 'weather'*{message}*");
    }

    // ── Policies (B) ───────────────────────────────────────────────────────────

    [Fact]
    public async Task A_policy_decides_a_tool_with_rules_of_its_own_and_reads_them_in_the_request()
    {
        var ran = new List<string>();
        var policy = new TestActionPolicy { Allowed = r => r.ToolName != "get_forecast" };
        await using var host = Host(WeatherFactory(ran),
            Weather(new() { ["get_forecast"] = new() { RequiredRoles = ["Operator"], RequiresConfirmation = true } }),
            services: s => s.AddMentorActionPolicy(policy));
        host.Auth.SignIn("ada", "Operator");
        host.Chat!.CallTool("get_alerts").Say("No alerts.");

        (await host.RunTurnAsync("any alerts? and the forecast for Rome")).Should().BeNull();

        host.Chat.Calls.Should().AllSatisfy(c => c.ToolNames.Should().NotContain("get_forecast"), "the policy says no");
        ran.Should().Equal(["get_alerts"]);
        var offer = policy.Seen.Select(s => s.Request)
            .First(r => r.ToolName == "get_forecast" && r.Stage == MentorActionStage.Offer);
        offer.Provenance.Should().Be(MentorActionProvenance.McpServer);
        offer.ProvenanceName.Should().Be("weather");
        offer.RequiredRoles.Should().Equal(["Operator"]);
        offer.RequiresConfirmation.Should().BeTrue();
    }

    // ── Without Tools ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Without_Tools_a_server_decides_as_before()
    {
        var ran = new List<string>();
        await using var host = Host(WeatherFactory(ran), Weather(requiresConfirmation: false));
        host.Chat!.CallTool("get_forecast", new { city = "Rome" }).Say("Sunny.");

        (await host.RunTurnAsync("the forecast for Rome")).Should().BeNull();

        ran.Should().Equal(["get_forecast"]);
        var builder = host.Get<McpToolsBuilder>();
        builder.RolesOfTool.Should().BeEmpty();
        builder.ReadOnlyToolNames.Should().BeEquivalentTo(["get_forecast", "get_alerts"], "the server's readOnlyHint");
        host.Logs.HasWarning("has rules for a tool").Should().BeFalse();
    }
}
