using System.Collections.Concurrent;
using A2A;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Extensions;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Server;

/// <summary>
/// Story 1850 — with the assistant turned off, every way into a turn is refused before the model: the hub and
/// <c>/mentor/chat</c> say so with the widget's text (the SSE <c>error</c> frame also with the code <c>assistant.off</c>),
/// an A2A task fails saying why. The MCP server's actions stay: they run the application's code and call no model.
/// </summary>
public sealed class AssistantOffTransportTests
{
    private const string OffText = "The assistant was turned off by the administrator";

    private static Action<IServiceCollection> Off => s => s.AddSingleton<IMentorAssistantStatus>(new TestAssistantSwitch(on: false));

    [Fact]
    public async Task The_sse_stream_sends_an_error_frame_with_the_code_and_the_model_is_not_called()
    {
        await using var app = await ServerAppFactory.CreateAsync(o => o.MemoryAutoCapture = false, configureServices: Off);
        app.Chat.Say("I should not be asked.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var body = await app.Client.GetStringAsync("/mentor/chat?message=" + Uri.EscapeDataString("hi"), deadline.Token);

        var frames = body.Split('\n').Where(l => l.StartsWith("data: ", StringComparison.Ordinal)).Select(l => l[6..]).ToList();
        frames.Should().Contain($"{{\"type\":\"error\",\"message\":\"{OffText}\",\"code\":\"assistant.off\"}}", "Body: {0}", body);
        frames.Should().NotContain(f => f.Contains("\"type\":\"chunk\"", StringComparison.Ordinal));
        frames.Last().Should().Contain("\"type\":\"completed\"", "the stream still ends as every stream does");
        app.Chat.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task An_sse_error_of_a_turn_that_ran_carries_no_code()
    {
        await using var app = await ServerAppFactory.CreateAsync(o => o.MemoryAutoCapture = false);
        app.Chat.ThrowOnNextCall = new InvalidOperationException("model down");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var body = await app.Client.GetStringAsync("/mentor/chat?message=" + Uri.EscapeDataString("hi"), deadline.Token);

        var errors = body.Split('\n').Where(l => l.StartsWith("data: {\"type\":\"error\"", StringComparison.Ordinal)).ToList();
        errors.Should().NotBeEmpty("Body: {0}", body);
        errors.Should().NotContain(e => e.Contains("\"code\"", StringComparison.Ordinal), "only a refusal before the model has a code");
    }

    [Fact]
    public async Task The_hub_sends_the_error_text_and_the_model_is_not_called()
    {
        await using var app = await ServerAppFactory.CreateAsync(o => o.MemoryAutoCapture = false, configureServices: Off);
        app.Chat.Say("I should not be asked.");
        var hub = app.CreateHubConnection();
        var errors = new ConcurrentQueue<string>();
        hub.On<string>("Error", errors.Enqueue);
        await hub.StartAsync();
        try
        {
            await hub.InvokeAsync("SendMessage", "hi", null);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (errors.IsEmpty) await Task.Delay(20, deadline.Token);

            errors.Should().Equal([OffText]);
            app.Chat.CallCount.Should().Be(0);
        }
        finally { await hub.DisposeAsync(); }
    }

    [Fact]
    public async Task An_a2a_task_fails_saying_the_assistant_is_off_and_the_model_is_not_called()
    {
        await using var app = await ServerAppFactory.CreateAsync(
            configure: o => { o.A2AServerEnabled = true; o.A2AServerUrl = "http://localhost/a2a"; o.MemoryAutoCapture = false; },
            configureServices: Off,
            configureApp: a => a.UseEndpoints(e => e.MapMentorAgentA2A()));
        app.Chat.Say("I should not be asked.");

        var card = await new A2A.A2ACardResolver(new Uri("http://localhost"), app.Client).GetAgentCardAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var response = await A2A.A2AClientFactory.Create(card, app.Client)
            .SendMessageAsync("how many orders are open?", A2A.Role.User, null, deadline.Token);

        response.Task?.Status?.State.Should().Be(A2A.TaskState.Failed);
        string.Join("", (response.Task?.Status?.Message?.Parts ?? []).Select(p => p.Text)).Should().Be($"Error: {OffText}.");
        app.Chat.CallCount.Should().Be(0, "neither the turn nor the grounded retry asks the model");
    }

    [Fact]
    public async Task The_mcp_servers_actions_still_run_and_call_no_model()
    {
        await using var app = await ServerAppFactory.CreateAsync(
            configure: o => o.McpServerEnabled = true,
            configureServices: Off,
            mapEndpoints: e => e.MapMentorAgentMcp());

        var session = await McpTestSession.OpenAsync(app.Client);
        (await session.ListToolNamesAsync()).Should().Contain("count_open_orders");
        var (_, isError) = await session.CallAsync("count_open_orders");

        isError.Should().BeFalse("an action is the application's own code, not the assistant");
        app.Chat.CallCount.Should().Be(0);
    }
}
