using FluentAssertions;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Models;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Novior.MentorAgent.Tests.Levels;

/// <summary>
/// Story 1943 — the remote agents of the application, read from outside: <see cref="IMentorAgentCatalog.RemoteAgents"/>
/// lists those of <see cref="MentorOptions.RemoteAgents"/> and those an <see cref="IMentorAgentSource"/> declares in
/// <see cref="MentorAgentSourceResult.RemoteAgents"/>, with a name and an address that carries no key, and within
/// <see cref="MentorRemoteAgentLimits.MaxPerSource"/> per source.
/// </summary>
public sealed class RemoteAgentCatalogTests
{
    /// <summary>Two agents, one of them an A2A agent it built: it declares that one remote, the first time only if asked.</summary>
    private sealed class A2ASource(bool declare = true) : IMentorAgentSource
    {
        internal bool Fail { get; set; }

        public Task<IReadOnlyList<AIAgent>> GetAgentsAsync(MentorAgentSourceContext context, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<MentorAgentSourceResult> LoadAsync(MentorAgentSourceContext context, CancellationToken ct = default)
        {
            if (Fail) throw new InvalidOperationException("down");
            return Task.FromResult(new MentorAgentSourceResult(
                [
                    new ChatClientAgent(context.ChatClient, "You handle returns.", "ReturnsAgent", "Handles returns."),
                    new ChatClientAgent(context.ChatClient, "You ask the carrier.", "CarrierAgent", "Asks the carrier."),
                ],
                [])
            {
                RemoteAgents = declare
                    ? [new MentorRemoteAgentInfo("CarrierAgent", "https://carrier.example/.well-known/agent-card.json?key=s3cret")]
                    : [],
            });
        }
    }

    private static MentorRemoteAgent Remote(string name, string url)
        => new() { Name = name, Description = name + " of another system.", AgentCardUrl = url, Headers = new() { ["Authorization"] = "Bearer s3cret" } };

    private static string SourceName => typeof(A2ASource).FullName!;

    [Fact]
    public async Task The_remote_agents_of_the_options_are_listed_with_their_name_and_an_address_without_its_key()
    {
        await using var host = MentorHostFixture.Create(o =>
        {
            o.MemoryAutoCapture = false;
            o.RemoteAgents =
            [
                Remote("Warehouse", "https://agent:pwd@warehouse.example:8443/a2a/card.json?api-key=s3cret#top"),
                Remote("Billing", "https://billing.example/.well-known/agent-card.json"),
            ];
        });

        host.Get<IMentorAgentCatalog>().RemoteAgents.Should().Equal(
            new MentorRemoteAgentInfo("Warehouse", "https://warehouse.example:8443/a2a/card.json"),
            new MentorRemoteAgentInfo("Billing", "https://billing.example/.well-known/agent-card.json"));
        string.Join("|", host.Get<IMentorAgentCatalog>().RemoteAgents).Should().NotContain("s3cret").And.NotContain("pwd");
    }

    [Fact]
    public async Task An_agent_a_source_declares_remote_is_listed_after_a_session_asked_for_it_and_one_it_does_not_declare_is_not()
    {
        await using var host = MentorHostFixture.Create(o => o.MemoryAutoCapture = false,
            s => s.AddSingleton<IMentorAgentSource>(new A2ASource()));
        host.Chat!.SayRepeatedly("ok", 4);
        var catalog = host.Get<IMentorAgentCatalog>();
        catalog.RemoteAgents.Should().BeEmpty("no session has asked the source yet");

        await host.RunTurnAsync("ciao");

        catalog.RemoteAgents.Should().Equal(
            new MentorRemoteAgentInfo("CarrierAgent", "https://carrier.example/.well-known/agent-card.json") { Source = SourceName });
        catalog.RemoteAgents.Select(a => a.Name).Should().NotContain("ReturnsAgent",
            "an agent the source does not declare remote is the application's own, as far as MentorAgent can tell");
    }

    [Fact]
    public async Task Without_remote_agents_the_list_is_empty()
    {
        await using var host = MentorHostFixture.Create(o => o.MemoryAutoCapture = false,
            s => s.AddSingleton<IMentorAgentSource>(new A2ASource(declare: false)));
        host.Chat!.SayRepeatedly("ok", 4);

        await host.RunTurnAsync("ciao");

        host.Get<IMentorAgentCatalog>().RemoteAgents.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task A_source_that_fails_later_keeps_what_it_declared_and_a_bad_declaration_is_left_out_with_one_warning()
    {
        var source = new A2ASource();
        await using var host = MentorHostFixture.Create(o => o.MemoryAutoCapture = false,
            s => s.AddSingleton<IMentorAgentSource>(source));
        host.Chat!.SayRepeatedly("ok", 8);
        await host.RunTurnAsync("ciao");

        source.Fail = true;
        await using (var other = host.Get<IServiceScopeFactory>().CreateAsyncScope())
            try { await other.ServiceProvider.GetRequiredService<IMentorOrchestrator>().SendMessageAsync("ciao"); }
            catch (Exception) { /* the session of a failing source still answers; nothing to assert here */ }

        var catalog = host.Get<IMentorAgentCatalog>();
        catalog.RemoteAgents.Select(a => a.Name).Should().Equal("CarrierAgent");

        var internals = host.Get<MentorAgentCatalog>();
        internals.Declare("Other.Source", [new MentorRemoteAgentInfo("", "https://x.example/"), new MentorRemoteAgentInfo("Ftp", "ftp://x.example/card")]);
        internals.Declare("Other.Source", [new MentorRemoteAgentInfo("Relative", "/card.json")]);
        catalog.RemoteAgents.Select(a => a.Name).Should().Equal("CarrierAgent");
        host.Logs.Records.Count(r => r.Message.Contains("remote-agents.shape")).Should().Be(1, host.Logs.WarningText);
    }

    [Fact]
    public async Task A_source_that_declares_an_agent_per_session_keeps_the_most_recent_within_the_limit_with_one_warning()
    {
        await using var host = MentorHostFixture.Create(o => o.MemoryAutoCapture = false);
        var catalog = host.Get<MentorAgentCatalog>();
        const int max = MentorRemoteAgentLimits.MaxPerSource;

        for (var i = 0; i <= max; i++)
            catalog.Declare("PerUser.Source", [new MentorRemoteAgentInfo($"Agent{i}", $"https://u{i}.example/card")]);

        var names = catalog.RemoteAgents.Select(a => a.Name).ToList();
        names.Should().HaveCount(max).And.NotContain("Agent0").And.Contain("Agent1").And.EndWith($"Agent{max}");

        // Declared again, an old agent is the most recent: the one now least recent leaves in its place.
        catalog.Declare("PerUser.Source", [new MentorRemoteAgentInfo("Agent1", "https://u1.example/card")]);
        catalog.Declare("PerUser.Source", [new MentorRemoteAgentInfo("AgentNew", "https://new.example/card")]);
        names = catalog.RemoteAgents.Select(a => a.Name).ToList();
        names.Should().HaveCount(max).And.Contain("Agent1").And.NotContain("Agent2").And.EndWith("AgentNew");

        host.Logs.Records.Count(r => r.Message.Contains("remote-agents.capped")).Should().Be(1, host.Logs.WarningText);
        host.Logs.Records.Single(r => r.Message.Contains("remote-agents.capped")).Message
            .Should().Contain("PerUser.Source").And.NotContain("Agent0").And.NotContain("example",
                "the warning names the source and the limit, not the agents or their addresses");
    }
}
