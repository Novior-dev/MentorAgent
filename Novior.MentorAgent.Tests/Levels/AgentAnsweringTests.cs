using FluentAssertions;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Novior.MentorAgent.Tests.Levels;

/// <summary>
/// Story 1942 — who answers, turn by turn: <see cref="IMentorStateService.OnAgentAnswering"/> names the assistant when
/// it answers alone, and the specialist or the agent of another system when it delegates, once each and in order.
/// </summary>
public sealed class AgentAnsweringTests
{
    /// <summary>An agent source with one agent it built; it declares it remote only if asked (story 1943).</summary>
    private sealed class CarrierSource(bool declareRemote) : IMentorAgentSource
    {
        public Task<IReadOnlyList<AIAgent>> GetAgentsAsync(MentorAgentSourceContext context, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<MentorAgentSourceResult> LoadAsync(MentorAgentSourceContext context, CancellationToken ct = default)
            => Task.FromResult(new MentorAgentSourceResult(
                [new ChatClientAgent(context.ChatClient, "You ask the carrier.", "CarrierAgent", "Asks the carrier.")],
                [])
            {
                RemoteAgents = declareRemote
                    ? [new MentorRemoteAgentInfo("CarrierAgent", "https://carrier.example/.well-known/agent-card.json")]
                    : [],
            });
    }

    private static List<MentorAnswerer> Answerers(MentorHostFixture host)
        => host.Recorder!.Log
            .Where(e => e.Event == nameof(RecordingStateService.NotifyAgentAnswering))
            .Select(e => (MentorAnswerer)e.Args[0]!)
            .ToList();

    private static string Show(IEnumerable<MentorAnswerer> answerers)
        => string.Join(", ", answerers.Select(a => $"{a.Kind}:{a.Name}"));

    /// <summary>
    /// One brain, told apart by what it is given: the coordinator delegates to the carrier, the router hands off to
    /// the carrier, the carrier answers, the coordinator relays.
    /// </summary>
    private static void Delegate(FakeChatClient chat)
        => chat.Respond((messages, options) =>
        {
            var tools = options?.Tools?.Select(t => t.Name).ToList() ?? [];
            var instructions = (options?.Instructions ?? "")
                               + string.Concat(messages.Where(m => m.Role == ChatRole.System).Select(m => m.Text));

            if (tools.Contains("route_to_specialist"))
                return messages.LastOrDefault()?.Contents.OfType<FunctionResultContent>().Any() == true
                    ? Text("The carrier says it ships tomorrow.")
                    : Call("route_to_specialist", new() { ["request"] = "when does order 7 ship?", ["specialist"] = "CarrierAgent" });

            if (instructions.Contains("You ask the carrier.", StringComparison.Ordinal))
                return Text("It ships tomorrow.");

            if (tools.Count > 0 && tools.All(t => t.StartsWith("handoff_to", StringComparison.Ordinal)))
                return Call(options!.Tools!.FirstOrDefault(t => (t.Description ?? "").Contains("carrier", StringComparison.OrdinalIgnoreCase))?.Name
                            ?? tools[0], []);

            return Text("SAFE");

            ChatResponse Text(string text) => new(new ChatMessage(ChatRole.Assistant, text)) { ModelId = chat.ModelId };
            ChatResponse Call(string name, Dictionary<string, object?> args)
                => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), name, args)]))
                {
                    ModelId = chat.ModelId,
                };
        });

    private static MentorHostFixture HostWithTheCarrier(bool declareRemote, Action<Novior.MentorAgent.Options.MentorOptions>? configure = null)
        => MentorHostFixture.Create(o => { o.MemoryAutoCapture = false; configure?.Invoke(o); },
            s => s.AddSingleton<IMentorAgentSource>(new CarrierSource(declareRemote)),
            withRecorder: true);

    [Fact]
    public async Task A_turn_the_assistant_answers_alone_names_the_coordinator_once()
    {
        await using var host = MentorHostFixture.Create(o => o.MemoryAutoCapture = false, withRecorder: true);
        host.Chat!.SayRepeatedly("one two three four five", 1);

        (await host.RunTurnAsync("hi")).Should().BeNull();

        var answerers = Answerers(host);
        answerers.Should().ContainSingle("one agent answered, in several pieces of text: {0}", Show(answerers));
        answerers[0].Kind.Should().Be(MentorAnswererKind.Coordinator);
        answerers[0].Name.Should().Be("main_coordinator");
        answerers[0].Team.Should().BeNull();
    }

    [Fact]
    public async Task Each_turn_names_who_answers_it()
    {
        await using var host = MentorHostFixture.Create(o => o.MemoryAutoCapture = false, withRecorder: true);
        host.Chat!.Say("First.").Say("Second.");

        await host.RunTurnAsync("hi");
        await host.RunTurnAsync("again");

        Answerers(host).Select(a => a.Kind).Should().Equal(MentorAnswererKind.Coordinator, MentorAnswererKind.Coordinator);
    }

    [Fact]
    public async Task A_delegated_turn_names_the_specialist_and_not_the_coordinator()
    {
        await using var host = HostWithTheCarrier(declareRemote: false);
        Delegate(host.Chat!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        (await host.RunTurnAsync("when does order 7 ship?", deadline.Token)).Should().BeNull();

        var answerers = Answerers(host);
        Show(answerers).Should().Be("Specialist:CarrierAgent",
            "the specialist's words are the answer, and the coordinator only relays them. Warnings: {0}", host.Logs.WarningText);
    }

    [Fact]
    public async Task An_agent_its_source_declared_remote_is_named_remote()
    {
        await using var host = HostWithTheCarrier(declareRemote: true);
        Delegate(host.Chat!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        (await host.RunTurnAsync("when does order 7 ship?", deadline.Token)).Should().BeNull();

        Show(Answerers(host)).Should().Be("Remote:CarrierAgent",
            "the source declared it an agent of another system. Warnings: {0}", host.Logs.WarningText);
    }

    /// <summary>
    /// Story 1788 — the answer of an agent a source built and declared remote is content the application does not
    /// control: no A2A client of MentorAgent's wraps it, and the delegation exposes the conversation to it. A specialist's
    /// answer does not.
    /// </summary>
    [Theory]
    [Trait("Rule", "confirm.after-untrusted-content")]
    [InlineData(true, "CarrierAgent")]
    [InlineData(false, null)]
    public async Task The_answer_of_an_agent_its_source_declared_remote_exposes_the_conversation(bool declareRemote, string? source)
    {
        await using var host = HostWithTheCarrier(declareRemote, o => o.ConfirmWritesAfterUntrustedContent = true);
        Delegate(host.Chat!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        (await host.RunTurnAsync("when does order 7 ship?", deadline.Token)).Should().BeNull();

        host.Get<MentorTurnContext>().ExposedBy.Should().Be(source, "Warnings: {0}", host.Logs.WarningText);
    }
}
