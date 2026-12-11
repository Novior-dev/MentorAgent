using System.Collections.Concurrent;
using FluentAssertions;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace Novior.MentorAgent.Tests.Server;

/// <summary>
/// Story 1942 — who answers, on the two transports a client in another language reads: the SSE frame
/// <c>answering</c> and the hub's <c>AgentAnswering</c> message carry the same values, before the text. A client of
/// before reads the same text (<see cref="SseFrameParityTests.A_client_that_ignores_unknown_frames_still_receives_the_whole_answer"/>).
/// </summary>
public sealed class AgentAnsweringWireTests
{
    [Theory]
    [InlineData(MentorAnswererKind.Coordinator, "coordinator")]
    [InlineData(MentorAnswererKind.Specialist, "specialist")]
    [InlineData(MentorAnswererKind.Remote, "remote")]
    [InlineData(MentorAnswererKind.TeamMember, "teamMember")]
    public void Each_kind_has_the_word_the_readme_gives_on_both_transports(MentorAnswererKind kind, string word)
        // One mapping for the hub's AgentAnswering and the SSE frame answering: the words a client in any language reads.
        => Novior.MentorAgent.Server.Hubs.MentorAnswererWire.Kind(kind).Should().Be(word);

    [Fact]
    public async Task The_sse_stream_names_who_answers_before_the_text()
    {
        await using var app = await ServerAppFactory.CreateAsync(o => o.MemoryAutoCapture = false);
        app.Chat.Say("Hello from the server");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var body = await app.Client.GetStringAsync("/mentor/chat?message=" + Uri.EscapeDataString("hi"), deadline.Token);

        var frames = body.Split('\n').Where(l => l.StartsWith("data: ", StringComparison.Ordinal)).Select(l => l[6..]).ToList();
        var answering = frames.FindIndex(f => f.Contains("\"type\":\"answering\"", StringComparison.Ordinal));
        var firstChunk = frames.FindIndex(f => f.Contains("\"type\":\"chunk\"", StringComparison.Ordinal));

        answering.Should().BeGreaterThanOrEqualTo(0, "Body: {0}", body);
        frames[answering].Should().Be("{\"type\":\"answering\",\"kind\":\"coordinator\",\"name\":\"main_coordinator\"}",
            "no team for an agent that is not a team member");
        frames.Count(f => f.Contains("\"type\":\"answering\"", StringComparison.Ordinal)).Should().Be(1);
        answering.Should().BeLessThan(firstChunk, "who answers comes before the text. Body: {0}", body);
    }

    [Fact]
    public async Task The_hub_names_who_answers_with_the_values_of_the_sse_frame()
    {
        await using var app = await ServerAppFactory.CreateAsync(o => o.MemoryAutoCapture = false);
        app.Chat.Say("Hello over the hub");
        var hub = app.CreateHubConnection();
        var order = new ConcurrentQueue<string>();
        var answering = new ConcurrentQueue<(string Kind, string Name, string? Team)>();
        var completed = 0;
        hub.On<string, string, string?>("AgentAnswering", (kind, name, team) =>
        {
            answering.Enqueue((kind, name, team));
            order.Enqueue("AgentAnswering");
        });
        hub.On<string>("StreamingChunk", _ => order.Enqueue("StreamingChunk"));
        hub.On("StreamingCompleted", () => Interlocked.Increment(ref completed));
        await hub.StartAsync();
        try
        {
            await hub.InvokeAsync("SendMessage", "hi", null);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (Volatile.Read(ref completed) == 0) await Task.Delay(20, deadline.Token);

            answering.Should().Equal([("coordinator", "main_coordinator", (string?)null)]);
            order.First().Should().Be("AgentAnswering", "before the first chunk: {0}", string.Join(", ", order));
        }
        finally { await hub.DisposeAsync(); }
    }
}
