using System.Runtime.CompilerServices;

namespace Novior.MentorAgent.Middleware;

/// <summary>
/// BUG-312 — the first request of the second attempt at an A2A request declares only the tools that return data. The
/// second attempt is required to call a tool (BUG-081), and with every tool of the turn on that request a model that had
/// rightly said the application cannot do something called one anyway: asked over A2A to delete the cancelled orders
/// and to reset the demo data, actions the caller may not run, it navigated to a page, or read the orders and then
/// cancelled one. A navigation, a UI action, a memory write, a skill and an action that changes data are not a lookup.
///
/// <para>
/// Armed by the orchestrator for the run of the second attempt, and consumed by that run's first request: the follow-ups
/// of the turn, after a tool result, declare the turn's tools again, so a change request whose second attempt first reads
/// can still call its action. Path A only, inside the tool filter, the forced read and the role filter, so it narrows what
/// they kept. On Path B the host's agent receives the tools with the run options, and the orchestrator narrows them there.
/// </para>
/// </summary>
internal sealed class GroundingRetryToolsChatClient(IChatClient innerClient, Func<AITool, bool> returnsData, ILogger logger)
    : DelegatingChatClient(innerClient)
{
    private int _armed;

    /// <summary>Whether the next request is the first of the second attempt. Set at the start of every run, so a run that failed before its first request leaves nothing behind.</summary>
    internal void Arm(bool armed) => Volatile.Write(ref _armed, armed ? 1 : 0);

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => base.GetResponseAsync(messages, Narrow(options), cancellationToken);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(messages, Narrow(options), cancellationToken))
            yield return update;
    }

    private ChatOptions? Narrow(ChatOptions? options)
    {
        if (Interlocked.Exchange(ref _armed, 0) == 0 || options?.Tools is not { Count: > 0 } tools) return options;

        var kept = tools.Where(returnsData).ToList();
        if (kept.Count == tools.Count) return options;

        logger.LogDebug(
            "[MentorAgent:A2A] The second attempt's first request declares only the tools that return data; left out: {Names}.",
            string.Join(", ", tools.Except(kept).Select(t => t.Name)));

        var narrowed = options.Clone();
        if (kept.Count == 0)
        {
            // Nothing returns data: a required call could only be one that changes something. The reply is judged.
            narrowed.Tools = null;
            narrowed.ToolMode = null;
            return narrowed;
        }

        narrowed.Tools = kept;
        // A call required by name, of a tool left out, becomes a call of any tool kept.
        if (narrowed.ToolMode is RequiredChatToolMode { RequiredFunctionName: { } name } && kept.All(t => t.Name != name))
            narrowed.ToolMode = ChatToolMode.RequireAny;
        return narrowed;
    }
}
