using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Core.Mcp;
using Novior.MentorAgent.Models;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Federation;

/// <summary>
/// Story 760 slice C — <see cref="IMentorActionCatalog.GetMcpTools"/>: the tools of the MCP servers the application
/// consumes as MentorAgent offers them, server by server in the order of the configuration, with the rules the library
/// applies to each (<see cref="MentorMcpServer.Tools"/>, else the server's). The bridge reads it for the inventory.
/// </summary>
[Trait("Rule", "mcp.tool-catalog")]
public sealed class McpToolCatalogTests
{
    private static MentorMcpServer Server(string name, bool requiresConfirmation = false)
        => new() { Name = name, ServerUrl = $"http://127.0.0.1:59999/{name}", RequiresConfirmation = requiresConfirmation };

    private static MentorHostFixture Host(FakeMcpSessionFactory factory, MentorMcpServer[] servers,
        Action<MentorOptions>? configure = null)
        => MentorHostFixture.Create(o =>
        {
            o.MemoryAutoCapture = false;
            o.McpServers = servers;
            configure?.Invoke(o);
        }, s => s.AddSingleton<IMcpSessionFactory>(factory));

    /// <summary>A new visitor's connection: the builder of a scope of its own, as a new session builds its tools.</summary>
    private static async Task ConnectAsync(MentorHostFixture host)
    {
        await using var scope = host.Get<IServiceScopeFactory>().CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<McpToolsBuilder>().BuildAsync();
    }

    /// <summary>
    /// A weather server: <c>get_forecast</c> and <c>get_alerts</c> it marks <c>readOnlyHint</c>, <c>delete_alert</c> it
    /// does not.
    /// </summary>
    private static void Weather(FakeMcpSessionFactory factory) => factory.Servers["weather"] = (
    [
        AIFunctionFactory.Create((string city) => "sunny", "get_forecast", "Gives the forecast for a city"),
        AIFunctionFactory.Create(() => "none", "get_alerts", "Lists the weather alerts"),
        AIFunctionFactory.Create((int id) => "deleted", "delete_alert", "Deletes a weather alert"),
    ], ["get_forecast", "get_alerts"]);

    [Fact]
    public async Task The_catalogue_lists_each_servers_tools_in_the_configured_order_with_the_rules_the_library_applies()
    {
        var factory = new FakeMcpSessionFactory();
        Weather(factory);
        factory.Servers["maps"] = (
        [
            AIFunctionFactory.Create((string to) => "north", "route", "Gives the route to a place"),
            AIFunctionFactory.Create((string place) => "0,0", "geocode", "Gives the coordinates of a place"),
            AIFunctionFactory.Create(() => "opened", "navigate_to", "Opens a place on the map"),
        ], []);
        var weather = Server("weather");
        weather.Tools = new Dictionary<string, MentorMcpToolRules>
        {
            ["get_forecast"] = new() { RequiredRoles = ["Operator"], ReadOnly = true },
            ["DELETE_ALERT"] = new() { RequiresConfirmation = true, ReadOnly = true },
        };
        var maps = Server("maps", requiresConfirmation: true);
        maps.AllowedTools = ["route", "navigate_to"];
        await using var host = Host(factory, [weather, maps]);
        var catalog = host.Get<IMentorActionCatalog>();
        catalog.GetMcpTools().Should().BeEmpty("no session has connected to a server yet");

        host.Chat!.Say("Hello.");
        (await host.RunTurnAsync("hello")).Should().BeNull();

        catalog.GetMcpTools().Should().BeEquivalentTo(
            [
                new MentorMcpToolInfo { Server = "weather", Name = "get_forecast", RequiredRoles = ["Operator"], ReadOnly = true },
                // The server's readOnlyHint is its word, not the application's.
                new MentorMcpToolInfo { Server = "weather", Name = "get_alerts" },
                // Found ignoring case; a confirmation voids the read-only claim, as for an action.
                new MentorMcpToolInfo { Server = "weather", Name = "delete_alert", RequiresConfirmation = true },
                // geocode is left out by AllowedTools, navigate_to by its name, one of MentorAgent's tools (BUG-246).
                new MentorMcpToolInfo { Server = "maps", Name = "route", RequiresConfirmation = true },
            ],
            o => o.WithStrictOrdering().ComparingByMembers<MentorMcpToolInfo>());
        catalog.GetActions().Should().NotContain(a => a.ToolName == "get_forecast", "the server's tools are not actions of the application");
    }

    [Theory]
    [InlineData("north", "south")]
    [InlineData("south", "north")]
    public async Task A_name_two_servers_give_is_listed_with_each_and_the_first_is_the_one_the_agent_calls(string first, string second)
    {
        var ran = new List<string>();
        var factory = new FakeMcpSessionFactory();
        foreach (var name in new[] { "north", "south" })
            factory.Servers[name] = ([AIFunctionFactory.Create((string city) => { ran.Add(name); return "sunny"; }, "get_forecast", "Gives the forecast for a city")], []);
        await using var host = Host(factory, [Server(first), Server(second)]);
        host.Chat!.CallTool("get_forecast", new { city = "Rome" }).Say("Sunny.");

        (await host.RunTurnAsync("the forecast for Rome")).Should().BeNull();

        var listed = host.Get<IMentorActionCatalog>().GetMcpTools();
        listed.Select(t => (t.Server, t.Name)).Should().Equal([(first, "get_forecast"), (second, "get_forecast")]);
        ran.Should().Equal([listed[0].Server], "the agent calls the tool the catalogue lists first, and never the other");
    }

    [Fact]
    public async Task A_name_one_server_confirms_is_confirmed_with_each_server_as_the_gate_decides_it()
    {
        var factory = new FakeMcpSessionFactory();
        foreach (var name in new[] { "north", "south" })
            factory.Servers[name] = ([AIFunctionFactory.Create(() => "sunny", "get_forecast", "Gives the forecast")], []);
        await using var host = Host(factory, [Server("north"), Server("south", requiresConfirmation: true)]);
        host.Chat!.Say("Hello.");

        (await host.RunTurnAsync("hello")).Should().BeNull();

        host.Get<MentorConfirmationBuilder>().RequiresApproval("get_forecast").Should().BeTrue("the gate asks by the name");
        host.Get<IMentorActionCatalog>().GetMcpTools().Should().HaveCount(2).And.OnlyContain(t => t.RequiresConfirmation);
    }

    [Fact]
    public async Task A_server_is_listed_with_what_its_last_connection_found_and_a_failed_one_keeps_it()
    {
        var factory = new FakeMcpSessionFactory();
        factory.Servers["docs"] = ([AIFunctionFactory.Create(() => "found", "search_docs", "Searches the docs")], []);
        var docs = Server("docs");
        docs.Shared = false;   // every session connects on its own
        await using var host = Host(factory, [docs]);
        var catalog = host.Get<IMentorActionCatalog>();

        await ConnectAsync(host);
        catalog.GetMcpTools().Select(t => t.Name).Should().Equal(["search_docs"]);

        factory.Servers["docs"] = (
        [
            AIFunctionFactory.Create(() => "found", "search_docs", "Searches the docs"),
            AIFunctionFactory.Create(() => "page", "fetch_page", "Fetches a page of the docs"),
        ], []);
        await ConnectAsync(host);
        catalog.GetMcpTools().Select(t => t.Name).Should().Equal(["search_docs", "fetch_page"], "the last connection found one more");

        factory.ThrowOnConnect = new InvalidOperationException("The server is down.");
        await ConnectAsync(host);
        catalog.GetMcpTools().Select(t => t.Name).Should().Equal(["search_docs", "fetch_page"], "a connection that fails keeps what the last one found");
    }

    [Fact]
    public async Task The_confirmation_is_read_as_for_an_action_the_predicate_at_every_call_and_none_while_confirmation_is_off()
    {
        var factory = new FakeMcpSessionFactory();
        Weather(factory);
        MentorMcpServer Ruled()
        {
            var weather = Server("weather");
            weather.Tools = new Dictionary<string, MentorMcpToolRules> { ["delete_alert"] = new() { RequiresConfirmation = true, ReadOnly = true } };
            return weather;
        }

        var ask = false;
        await using (var host = Host(factory, [Ruled()], o => o.RequiresApproval = name => ask && name == "get_alerts"))
        {
            await ConnectAsync(host);
            var catalog = host.Get<IMentorActionCatalog>();
            catalog.GetMcpTools().Single(t => t.Name == "get_alerts").RequiresConfirmation.Should().BeFalse();
            ask = true;
            catalog.GetMcpTools().Single(t => t.Name == "get_alerts").RequiresConfirmation.Should().BeTrue("the predicate is read at every call");
        }

        await using (var host = Host(factory, [Ruled()], o => o.RequireConfirmation = false))
        {
            await ConnectAsync(host);
            var deleteAlert = host.Get<IMentorActionCatalog>().GetMcpTools().Single(t => t.Name == "delete_alert");
            deleteAlert.RequiresConfirmation.Should().BeFalse("nothing asks while RequireConfirmation is off");
            deleteAlert.ReadOnly.Should().BeFalse("a declared confirmation still voids the read-only claim");
        }
    }

    [Fact]
    public void A_catalogue_written_before_GetMcpTools_still_compiles_and_has_none()
        => ((IMentorActionCatalog)new OlderCatalog()).GetMcpTools().Should().BeEmpty();

    /// <summary>An application's own catalogue, written against 1.5.0: it implements only <c>GetActions</c>.</summary>
    private sealed class OlderCatalog : IMentorActionCatalog
    {
        public IReadOnlyList<MentorActionInfo> GetActions() => [];
    }
}
