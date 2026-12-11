using System.ComponentModel;
using System.Text.Json;
using FluentAssertions;
using Novior.MentorAgent.Models;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;
using Xunit;
using Xunit.Abstractions;

namespace Novior.MentorAgent.Tests.Federation;

/// <summary>
/// An MCP server made with the SDK MentorAgent consumes servers with, in its default configuration: since
/// ModelContextProtocol 2.0 the Streamable HTTP transport is stateless, with no <c>Mcp-Session-Id</c> and no GET.
/// Found by a maintainer of the console checking 1.4.1 (BUG-268): such a server was left out of every turn with
/// "connected but does not answer ping". Driven over a real socket, because the SDK's own answer is what is under test,
/// and it is the guard of the move to the next version of the SDK.
/// </summary>
public sealed class McpStatelessServerTests(ITestOutputHelper output)
{
    [McpServerToolType]
    private sealed class StockTools
    {
        [McpServerTool(Name = "look_up_stock"), Description("How many units of a product are in stock.")]
        public static int LookUpStock([Description("The product's id.")] int productId) => 12;
    }

    private static async Task<WebApplication> StartStatelessServerAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddMcpServer().WithHttpTransport().WithTools<StockTools>();   // the defaults: stateless
        var app = builder.Build();
        app.MapMcp("/mcp");
        await app.StartAsync();
        return app;
    }

    private static string Endpoint(WebApplication app)
        => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/mcp";

    /// <summary>What a ping got, in words: answered, a JSON-RPC error with its code, an HTTP error, or silence.</summary>
    private static async Task<string> PingAsync(McpClient client)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await client.PingAsync(cancellationToken: deadline.Token);
            return "answered";
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return "timeout: no answer within 5 s";
        }
        catch (McpProtocolException ex)
        {
            return $"JSON-RPC error {(int)ex.ErrorCode} ({ex.ErrorCode}): {ex.Message}";
        }
        catch (HttpRequestException ex)
        {
            return $"HTTP error {(int?)ex.StatusCode}: {ex.Message}";
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().FullName}: {ex.Message}";
        }
    }

    [Fact]
    public async Task What_a_stateless_server_of_the_SDK_answers_to_ping()
    {
        // The cause of BUG-268, measured on the client MentorAgent builds (McpSessionFactory: HttpClientTransport with an
        // endpoint and a name, the client's default protocol version). It is pinned below once known, so that the next
        // version of the SDK that changes it says so here.
        await using var server = await StartStatelessServerAsync();
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(Endpoint(server)), Name = "stateless" }));

        var ping = await PingAsync(client);
        output.WriteLine($"protocol {client.NegotiatedProtocolVersion}, session id {(client.SessionId is null ? "none" : "given")}, ping: {ping}");

        // Measured on ModelContextProtocol 2.3.0: the client prefers the 2026-07-28 revision, which has no session and no
        // ping, and the stateless server answers the ping 404 with a JSON-RPC error. The library no longer asks it.
        client.NegotiatedProtocolVersion.Should().Be("2026-07-28");
        client.SessionId.Should().BeNull("a stateless server gives no Mcp-Session-Id");
        ping.Should().StartWith("HTTP error 404").And.Contain("-32601").And.Contain("is not available on protocol version");
    }

    [Fact]
    public async Task A_stateless_server_of_the_SDK_reaches_the_model_with_its_tool()
    {
        // The application's view: a server over a URL is shared, so the pool opened it and, before BUG-268, pinged it.
        await using var server = await StartStatelessServerAsync();
        await using var host = MentorHostFixture.Create(o => o.McpServers =
        [
            new MentorMcpServer { Name = "stateless", ServerUrl = Endpoint(server) },
        ]);
        host.Chat!.Say("ok");

        (await host.RunTurnAsync()).Should().BeNull();

        host.Logs.WarningText.Should().NotContain("does not answer ping");
        host.FirstToolsSent.Should().Contain("look_up_stock", "the server connected and listed its tool");
    }

    [Fact]
    public async Task A_second_session_reuses_the_stateless_server_without_reconnecting()
    {
        // The reuse: the second session gets the pooled connection after the ping a cached session is asked. A ping a
        // sound server fails here makes the pool drop it and connect again, on every session.
        await using var server = await StartStatelessServerAsync();
        await using var host = MentorHostFixture.Create(o => o.McpServers =
        [
            new MentorMcpServer { Name = "stateless", ServerUrl = Endpoint(server) },
        ]);

        (await host.Get<Novior.MentorAgent.Core.McpToolsBuilder>().BuildAsync()).Select(t => t.Name)
            .Should().Contain("look_up_stock");
        await using var scope = host.Get<IServiceScopeFactory>().CreateAsyncScope();
        var tools = await scope.ServiceProvider.GetRequiredService<Novior.MentorAgent.Core.McpToolsBuilder>().BuildAsync();

        tools.Select(t => t.Name).Should().Contain("look_up_stock");
        host.Logs.WarningText.Should().NotContain("no longer answering", "a sound server is not reconnected");
        host.Get<Novior.MentorAgent.Core.Mcp.McpClientPool>().Connects.Should().Be(1);
    }

    /// <summary>
    /// A minimal server that answers everything but <c>ping</c>, which it does not know: the server of BUG-198. It
    /// answers, with an error, so it is up.
    /// </summary>
    private static async Task<WebApplication> StartServerWithoutPingAsync(bool pingAnswers404 = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapPost("/mcp", async (HttpContext ctx) =>
        {
            using var request = await JsonDocument.ParseAsync(ctx.Request.Body);
            var root = request.RootElement;
            if (!root.TryGetProperty("id", out var id))
            {
                ctx.Response.StatusCode = StatusCodes.Status202Accepted;   // a notification
                return;
            }

            if (pingAnswers404 && root.GetProperty("method").GetString() == "ping")
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;   // an HTTP error, not a JSON-RPC one
                return;
            }

            object answer = root.GetProperty("method").GetString() switch
            {
                "initialize" => new
                {
                    jsonrpc = "2.0", id,
                    result = new
                    {
                        protocolVersion = root.GetProperty("params").GetProperty("protocolVersion").GetString(),
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = "noping", version = "1" },
                    },
                },
                "tools/list" => new
                {
                    jsonrpc = "2.0", id,
                    result = new { tools = new object[] { new { name = "look_up_note", description = "A note", inputSchema = new { type = "object" } } } },
                },
                _ => new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } },   // ping included
            };
            await ctx.Response.WriteAsJsonAsync(answer);
        });
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task A_cached_session_whose_server_answers_ping_with_an_error_stays_in_use()
    {
        // BUG-268: a server that answers is up, even with an error. Read as dead, its session was dropped and opened
        // again on every session after the first.
        await using var server = await StartServerWithoutPingAsync();
        await using var host = MentorHostFixture.Create(o => o.McpServers =
        [
            new MentorMcpServer { Name = "noping", ServerUrl = Endpoint(server) },
        ]);

        await host.Get<Novior.MentorAgent.Core.McpToolsBuilder>().BuildAsync();
        await using var scope = host.Get<IServiceScopeFactory>().CreateAsyncScope();
        var tools = await scope.ServiceProvider.GetRequiredService<Novior.MentorAgent.Core.McpToolsBuilder>().BuildAsync();

        tools.Select(t => t.Name).Should().Contain("look_up_note");
        host.Logs.WarningText.Should().NotContain("no longer answering");
        host.Get<Novior.MentorAgent.Core.Mcp.McpClientPool>().Connects.Should().Be(1, "the cached session was asked, answered, and kept");
    }

    [Fact]
    public async Task A_cached_session_whose_server_went_away_is_reconnected_and_the_log_says_why()
    {
        // The ping still finds a session that died, and now says why it failed.
        var server = await StartServerWithoutPingAsync();
        var endpoint = Endpoint(server);
        await using var host = MentorHostFixture.Create(o => o.McpServers =
        [
            new MentorMcpServer { Name = "noping", ServerUrl = endpoint },
        ]);
        await host.Get<Novior.MentorAgent.Core.McpToolsBuilder>().BuildAsync();
        await server.DisposeAsync();

        await using var scope = host.Get<IServiceScopeFactory>().CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Novior.MentorAgent.Core.McpToolsBuilder>().BuildAsync();

        host.Logs.WarningText.Should().Contain("The ping of 'noping' failed: HttpRequestException");
        host.Logs.WarningText.Should().Contain("is no longer answering");
    }

    [Fact]
    public async Task A_server_on_an_older_revision_that_answers_ping_404_is_reconnected_for_each_session_not_left_out()
    {
        // The limit BUGS and the README write down: an HTTP error is not an answer, so the cached connection is taken
        // for gone and opened again; the new one is handed out without a ping, so the server keeps its tools.
        await using var server = await StartServerWithoutPingAsync(pingAnswers404: true);
        await using var host = MentorHostFixture.Create(o => o.McpServers =
        [
            new MentorMcpServer { Name = "noping", ServerUrl = Endpoint(server) },
        ]);

        await host.Get<Novior.MentorAgent.Core.McpToolsBuilder>().BuildAsync();
        await using var scope = host.Get<IServiceScopeFactory>().CreateAsyncScope();
        var tools = await scope.ServiceProvider.GetRequiredService<Novior.MentorAgent.Core.McpToolsBuilder>().BuildAsync();

        tools.Select(t => t.Name).Should().Contain("look_up_note", "the server is not left out");
        host.Logs.WarningText.Should().Contain("is no longer answering");
        host.Get<Novior.MentorAgent.Core.Mcp.McpClientPool>().Connects.Should().Be(2, "one connect more for the session that reused it");
    }
}
