using FluentAssertions;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Novior.MentorAgent.Tests.Levels;

/// <summary>
/// Story 1850 — with the assistant turned off (<see cref="IMentorAssistantStatus.IsOn"/> false) MentorAgent refuses the
/// turn before anything is built or asked of the model, and says so with the text the widget shows (<c>assistant.off</c>).
/// </summary>
public sealed class AssistantOffTurnTests
{
    private const string OffText = "The assistant was turned off by the administrator";

    /// <summary>A source that counts the sessions that asked it for agents: one is asked when a session is built.</summary>
    private sealed class CountingSource : IMentorAgentSource
    {
        internal int Loads;

        public Task<IReadOnlyList<AIAgent>> GetAgentsAsync(MentorAgentSourceContext context, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<MentorAgentSourceResult> LoadAsync(MentorAgentSourceContext context, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Loads);
            return Task.FromResult(new MentorAgentSourceResult([], []));
        }
    }

    private static MentorHostFixture Host(IMentorAssistantStatus? status, CountingSource? source = null)
        => MentorHostFixture.Create(o => o.MemoryAutoCapture = false, s =>
        {
            if (status is not null) s.AddSingleton(status);
            if (source is not null) s.AddSingleton<IMentorAgentSource>(source);
        }, withRecorder: true);

    private static List<string> Errors(MentorHostFixture host)
        => host.Recorder!.Log.Where(e => e.Event == nameof(RecordingStateService.NotifyError)).Select(e => (string)e.Args[0]!).ToList();

    [Fact]
    public async Task A_turn_with_the_assistant_off_is_refused_before_the_model_and_before_anything_is_built()
    {
        var source = new CountingSource();
        await using var host = Host(new TestAssistantSwitch(on: false), source);
        host.Chat!.Say("I should not be asked.");

        (await host.RunTurnAsync("hi")).Should().BeNull();

        host.Chat.CallCount.Should().Be(0, "no call to the model while the assistant is off");
        Errors(host).Should().Equal([OffText]);
        host.Recorder!.Log.Last(e => e.Event == nameof(RecordingStateService.NotifyBusyChanged)).Args[0].Should().Be(false);
        source.Loads.Should().Be(0, "the session is not built: the turn is refused before it");
        (await host.StoredHistoryAsync()).Should().BeEmpty("a refused turn leaves nothing in the conversation");
        host.Logs.Records.Should().Contain(r => r.Message.Contains("The assistant is turned off"));
    }

    [Fact]
    public async Task Without_a_status_or_with_the_assistant_on_the_turn_runs_as_before()
    {
        await using var without = Host(status: null);
        without.Chat!.Say("Hello.");
        await without.RunTurnAsync("hi");
        without.Chat.CallCount.Should().BeGreaterThan(0);
        Errors(without).Should().BeEmpty();

        await using var on = Host(new TestAssistantSwitch(on: true));
        on.Chat!.Say("Hello.");
        await on.RunTurnAsync("hi");
        on.Chat.CallCount.Should().BeGreaterThan(0);
        Errors(on).Should().BeEmpty();
    }

    [Fact]
    public async Task Turned_back_on_the_next_turn_reaches_the_model()
    {
        var assistant = new TestAssistantSwitch(on: false);
        await using var host = Host(assistant);
        host.Chat!.Say("Back.");

        await host.RunTurnAsync("first");
        host.Chat.CallCount.Should().Be(0);

        assistant.Set(true);
        await host.RunTurnAsync("second");

        host.Chat.CallCount.Should().BeGreaterThan(0, "the switch is read at the start of every turn");
        Errors(host).Should().Equal([OffText], "only the turn asked while it was off was refused");
    }

    [Fact]
    public async Task A_status_that_cannot_be_read_does_not_refuse_the_turn_and_says_why()
    {
        await using var host = Host(new TestAssistantSwitch(on: false) { ThrowOnce = new InvalidOperationException("switch down") });
        host.Chat!.Say("Hello.");

        await host.RunTurnAsync("hi");

        host.Chat.CallCount.Should().BeGreaterThan(0);
        host.Logs.HasWarning("IMentorAssistantStatus.IsOn could not be read").Should().BeTrue(host.Logs.WarningText);
    }
}
