using System.Collections.Concurrent;
using System.Text.Json;
using A2A;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Models;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Federation;

/// <summary>
/// BUG-313 — the headers configured for a remote agent (its credentials) go only where the application
/// configured them: the card's own host. A card that announces another host, or a redirect to one,
/// must not receive them.
/// </summary>
public sealed class A2ACredentialDestinationTests
{
    private const string Token  = "Bearer secret-token-313";
    private const string ApiKey = "api-key-313";

    [Fact]
    public async Task A_card_that_announces_another_host_does_not_receive_the_agents_headers()
    {
        await using var other = await StartRecorderAsync();
        // The same machine under another name: a different host as far as the URL is concerned.
        var elsewhere = $"http://localhost:{Port(other.App)}/a2a";
        await using var card = await StartCardHostAsync(elsewhere);

        // Builds the agent and sends it one message: the recorder answers 500, only what it received matters.
        var logs = await BuildAsync(Address(card.App));

        other.Received.Should().NotContain(r => r.Contains(Token, StringComparison.Ordinal) || r.Contains(ApiKey, StringComparison.Ordinal),
            "the credentials are configured for the card's host, not for a host the card names");
        logs.Records.Should().Contain(r => r.Level == LogLevel.Warning
                && r.Message.Contains("'Inventory'", StringComparison.Ordinal)
                && r.Message.Contains($"localhost:{Port(other.App)}", StringComparison.Ordinal)
                && r.Message.Contains("AllowedHosts", StringComparison.Ordinal),
            "the warning names the agent, the host left out and what to do");
        logs.Records.Should().NotContain(r => r.Message.Contains(Token, StringComparison.Ordinal) || r.Message.Contains(ApiKey, StringComparison.Ordinal),
            "a log never carries the headers");
    }

    [Fact]
    public async Task A_host_the_application_allows_receives_the_agents_requests()
    {
        await using var other = await StartRecorderAsync();
        var elsewhere = $"http://localhost:{Port(other.App)}/a2a";
        await using var card = await StartCardHostAsync(elsewhere);

        await BuildAsync(Address(card.App), allowedHosts: ["LOCALHOST"]);

        other.Received.Should().Contain(r => r.StartsWith("/a2a", StringComparison.Ordinal) && r.Contains(Token, StringComparison.Ordinal),
            "a host in AllowedHosts is the application's choice: loopback over http is allowed");
    }

    [Fact]
    public async Task A_redirect_of_the_card_to_another_host_does_not_carry_the_agents_headers()
    {
        await using var other = await StartRecorderAsync();
        var elsewhere = $"http://localhost:{Port(other.App)}";
        await using var card = await StartRedirectAsync(elsewhere);

        var logs = await BuildAsync(Address(card.App));

        other.Received.Should().NotContain(r => r.Contains(Token, StringComparison.Ordinal) || r.Contains(ApiKey, StringComparison.Ordinal),
            "a redirect is not the application's choice of destination");
        other.Received.Should().BeEmpty("the redirect is not followed at all");
        // The resolver may wrap it: the text of the whole chain is what the log prints.
        logs.ExceptionText.Should().Contain($"with a redirect to {elsewhere}/.well-known/agent-card.json")
            .And.Contain("set AgentCardUrl to it", "whoever has a legitimate redirect learns which address to configure");
    }

    [Fact]
    public async Task A_cookie_the_remote_sets_is_not_sent_back()
    {
        await using var peer = await StartAsync((app, peer) =>
        {
            app.MapGet("/.well-known/agent-card.json", (HttpContext ctx) =>
            {
                ctx.Response.Headers.SetCookie = "session=remote-cookie-313; Path=/";
                return Results.Text(JsonSerializer.Serialize(new AgentCard
                {
                    Name = "Inventory", Description = "Stock levels", Version = "1.0.0",
                    SupportedInterfaces = [new AgentInterface { Url = $"{ctx.Request.Scheme}://{ctx.Request.Host}/a2a", ProtocolBinding = ProtocolBindingNames.JsonRpc, ProtocolVersion = "1.0" }],
                }, A2AJsonUtilities.DefaultOptions), "application/json");
            });
            app.MapPost("/a2a", (HttpContext ctx) =>
            {
                peer.Received.Enqueue(ctx.Request.Path + " | " + string.Join("; ", ctx.Request.Headers.Select(h => $"{h.Key}={h.Value}")));
                return Results.StatusCode(500);
            });
        });

        await BuildAsync(Address(peer.App));

        peer.Received.Should().ContainSingle(r => r.StartsWith("/a2a", StringComparison.Ordinal) && r.Contains(Token, StringComparison.Ordinal),
            "the card's own host receives the message, with the headers");
        peer.Received.Should().NotContain(r => r.Contains("remote-cookie-313", StringComparison.Ordinal),
            "the client keeps no cookies a remote sets");
    }

    [Theory]
    [InlineData("https://a.example.com", "https://a.example.com/a2a", null, true)]
    [InlineData("https://a.example.com", "https://a.example.com:443/a2a", null, true)]
    [InlineData("https://a.example.com", "https://b.example.com/a2a", null, false)]
    [InlineData("https://a.example.com", "https://a.example.com:8443/a2a", null, false)]
    [InlineData("https://a.example.com", "https://b.example.com/a2a", "b.example.com", true)]
    [InlineData("https://a.example.com", "https://B.EXAMPLE.com/a2a", "b.example.com", true)]
    [InlineData("https://a.example.com", "https://b.example.com:8443/a2a", "b.example.com:8443", true)]
    [InlineData("https://a.example.com", "https://b.example.com/a2a", "b.example.com:8443", false)]
    [InlineData("https://a.example.com", "http://a.example.com/a2a", "a.example.com", false)]
    [InlineData("https://a.example.com", "http://b.example.com/a2a", "b.example.com", false)]
    [InlineData("http://a.example.com", "http://a.example.com/a2a", null, true)]
    [InlineData("http://127.0.0.1:5000", "http://localhost:5001/a2a", "localhost", true)]
    [InlineData("http://127.0.0.1:5000", "http://localhost:5001/a2a", null, false)]
    [InlineData("https://a.example.com", "ftp://a.example.com/a2a", "a.example.com", false)]
    public void An_announced_address_is_used_only_on_the_cards_origin_or_an_allowed_host(
        string cardUrl, string announced, string? allowed, bool used)
        => (A2ARemoteEndpointPolicy.Refusal(new Uri(cardUrl), new Uri(announced), allowed is null ? null : [allowed]) is null)
            .Should().Be(used);

    private static async Task<TestLogCollector> BuildAsync(string cardUrl, string[]? allowedHosts = null)
    {
        var logs = new TestLogCollector();
        var options = new MentorOptions
        {
            AppName = "TestApp",
            ScanAssemblies = [typeof(A2ACredentialDestinationTests).Assembly],
            RemoteAgents =
            [
                new MentorRemoteAgent
                {
                    Name = "Inventory", Description = "Stock levels", AgentCardUrl = cardUrl,
                    Headers = new Dictionary<string, string> { ["Authorization"] = Token, ["X-Api-Key"] = ApiKey },
                    AllowedHosts = allowedHosts,
                },
            ],
        };
        using var builder = new A2AAgentBuilder(new OptionsWrapper<MentorOptions>(options),
            new TypedLogger<A2AAgentBuilder>(new TestLoggerProvider(logs).CreateLogger("a2a")));
        var agents = await builder.BuildAsync();
        // Run while the builder (and its HttpClient) is alive.
        if (agents.Count > 0)
            try { await agents[0].RunAsync("What is the stock of product 7?"); }
            catch (Exception) { /* the recorder answers 500 */ }
        return logs;
    }

    private sealed class Peer(WebApplication app) : IAsyncDisposable
    {
        public WebApplication App { get; } = app;
        public ConcurrentQueue<string> Received { get; } = new();
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private static async Task<Peer> StartAsync(Action<WebApplication, Peer> map)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var host = new Peer(app);
        map(app, host);
        await app.StartAsync();
        return host;
    }

    private static Task<Peer> StartRecorderAsync() => StartAsync((app, host) => app.Run(ctx =>
    {
        host.Received.Enqueue(ctx.Request.Path + " | " + string.Join("; ", ctx.Request.Headers.Select(h => $"{h.Key}={h.Value}")));
        ctx.Response.StatusCode = 500;
        return Task.CompletedTask;
    }));

    private static Task<Peer> StartCardHostAsync(string interfaceUrl) => StartAsync((app, _) =>
        app.MapGet("/.well-known/agent-card.json", () => Results.Text(JsonSerializer.Serialize(new AgentCard
        {
            Name = "Inventory", Description = "Stock levels", Version = "1.0.0",
            SupportedInterfaces = [new AgentInterface { Url = interfaceUrl, ProtocolBinding = ProtocolBindingNames.JsonRpc, ProtocolVersion = "1.0" }],
        }, A2AJsonUtilities.DefaultOptions), "application/json")));

    private static Task<Peer> StartRedirectAsync(string target) => StartAsync((app, _) =>
        app.MapGet("/.well-known/agent-card.json", () => Results.Redirect(target + "/.well-known/agent-card.json")));

    private static string Address(WebApplication app)
        => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

    private static int Port(WebApplication app) => new Uri(Address(app)).Port;
}
