using FluentAssertions;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Extensions;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.Extensions.AI;
using Xunit;
using CallObserver = Novior.MentorAgent.Tests.Gating.ModelCallObserverTests.CallObserver;

namespace Novior.MentorAgent.Tests.Gating;

/// <summary>
/// BUG-315 — structured output (<see cref="IMentorStructured"/>), and the onboarding tour that is written with it, call
/// the model as every other call MentorAgent makes: counted on the dashboard under their model and handed to the action
/// observers, outside any session (<see cref="MentorModelCallPurpose.Other"/>). They went to the raw client: billed, and
/// counted nowhere.
/// </summary>
public sealed class StructuredOutputMeteringTests
{
    private sealed record ExtractedOrder(string Product, int Quantity);

    [Fact]
    public async Task A_structured_call_is_counted_and_reaches_the_observers_outside_any_session()
    {
        var observer = new CallObserver();
        await using var host = MentorHostFixture.Create(o => o.MemoryAutoCapture = false, s => s.AddMentorActionObserver(observer));
        host.Chat!.Respond((_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"product":"iPad","quantity":2}"""))
        {
            ModelId = host.Chat.ModelId,
            Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 2 },
        });
        var usage = host.Get<MentorTokenUsage>();
        var session = host.Get<MentorSessionTokenUsage>();
        var (requestsBefore, sessionBefore) = (usage.RequestCount, session.RequestCount);

        var result = await host.Get<IMentorStructured>().GenerateAsync<ExtractedOrder>("Two iPads please");
        await host.Get<MentorActionDecisions>().FlushAsync();

        result.Should().Be(new ExtractedOrder("iPad", 2), "the result is the same through the metering client");
        (usage.RequestCount - requestsBefore).Should().Be(1, "the call is billed, and counted under its model");
        session.RequestCount.Should().Be(sessionBefore, "it serves no session");
        var call = observer.Calls.Should().ContainSingle().Subject;
        call.Purpose.Should().Be(MentorModelCallPurpose.Other);
        call.SessionId.Should().BeNull();
        call.TurnId.Should().BeNull();
        call.AgentKind.Should().BeNull();
        (call.InputTokens, call.OutputTokens).Should().Be((10L, 2L));
    }
}
