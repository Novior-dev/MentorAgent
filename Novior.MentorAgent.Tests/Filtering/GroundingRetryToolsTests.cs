using FluentAssertions;
using Novior.MentorAgent.Middleware;
using Novior.MentorAgent.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Novior.MentorAgent.Tests.Filtering;

/// <summary>
/// BUG-312 — the first request of an A2A request's second attempt declares only the tools that return data
/// (<see cref="GroundingRetryToolsChatClient"/>). The orchestrator's choice of those tools is pinned over A2A in
/// <c>A2AServerSurfaceTests</c>; these pin the middleware's own rules.
/// </summary>
public sealed class GroundingRetryToolsTests
{
    private static readonly AITool Read = AIFunctionFactory.Create(() => 3, "count_open_orders");
    private static readonly AITool Write = AIFunctionFactory.Create(() => true, "issue_refund");

    private static (GroundingRetryToolsChatClient Client, FakeChatClient Inner) Client()
    {
        var inner = new FakeChatClient().Say("ok");
        return (new GroundingRetryToolsChatClient(inner, t => t.Name != "issue_refund", NullLogger.Instance), inner);
    }

    [Fact]
    public async Task Armed_the_next_request_declares_only_the_tools_that_return_data_and_the_one_after_it_every_tool()
    {
        var (client, inner) = Client();
        client.Arm(true);

        await client.GetResponseAsync("q", new ChatOptions { Tools = [Read, Write], ToolMode = ChatToolMode.RequireAny });
        await client.GetResponseAsync("q", new ChatOptions { Tools = [Read, Write] });

        inner.Calls[0].ToolNames.Should().Equal("count_open_orders");
        inner.Calls[0].ToolMode.Should().Be(ChatToolMode.RequireAny);
        inner.Calls[1].ToolNames.Should().Equal("count_open_orders", "issue_refund");
    }

    [Fact]
    public async Task Not_armed_a_request_keeps_every_tool()
    {
        var (client, inner) = Client();
        client.Arm(true);
        client.Arm(false);   // a run that is not a second attempt: the flag of a run that failed early does not carry over

        await client.GetResponseAsync("q", new ChatOptions { Tools = [Read, Write], ToolMode = ChatToolMode.RequireAny });

        inner.Calls[0].ToolNames.Should().Equal("count_open_orders", "issue_refund");
    }

    [Fact]
    public async Task A_call_required_by_name_of_a_tool_left_out_becomes_a_call_of_any_tool_kept()
    {
        var (client, inner) = Client();
        client.Arm(true);

        await client.GetResponseAsync("q",
            new ChatOptions { Tools = [Read, Write], ToolMode = ChatToolMode.RequireSpecific("issue_refund") });

        inner.Calls[0].ToolNames.Should().Equal("count_open_orders");
        inner.Calls[0].ToolMode.Should().Be(ChatToolMode.RequireAny);
    }

    [Fact]
    public async Task A_call_required_by_name_of_a_tool_kept_stays()
    {
        var (client, inner) = Client();
        client.Arm(true);

        await client.GetResponseAsync("q",
            new ChatOptions { Tools = [Read, Write], ToolMode = ChatToolMode.RequireSpecific("count_open_orders") });

        inner.Calls[0].ToolMode.Should().Be(ChatToolMode.RequireSpecific("count_open_orders"));
    }

    [Fact]
    public async Task Streaming_is_narrowed_the_same_way()
    {
        var (client, inner) = Client();
        client.Arm(true);

        await foreach (var _ in client.GetStreamingResponseAsync("q", new ChatOptions { Tools = [Read, Write] })) { }

        inner.Calls[0].ToolNames.Should().Equal("count_open_orders");
    }
}
