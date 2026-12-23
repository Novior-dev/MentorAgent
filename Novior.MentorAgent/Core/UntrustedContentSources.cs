using System.Runtime.CompilerServices;

namespace Novior.MentorAgent.Core;

/// <summary>
/// Story 1788 — the sources of content the application does not control, and the conversation's memory of having read
/// one (<see cref="MentorOptions.ConfirmWritesAfterUntrustedContent"/>). What was read stays in the history the model
/// reads in the next turns, so the source is kept in the conversation's session, which travels with its snapshot, and
/// a new conversation starts unexposed.
/// </summary>
internal static class UntrustedContentSources
{
    /// <summary>The key of the source in the session's state.</summary>
    internal const string SessionKey = "mentoragent.untrusted-content-source";

    /// <summary>
    /// Whether the application trusts <paramref name="source"/> (<see cref="MentorOptions.IsTrustedContentSource"/>). A
    /// predicate that throws trusts nothing, and says so.
    /// </summary>
    internal static bool IsTrusted(MentorOptions options, string source, ILogger logger)
    {
        try
        {
            return options.IsTrustedContentSource?.Invoke(source) == true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "[MentorAgent] IsTrustedContentSource threw for '{Source}': the source is not trusted.", source);
            return false;
        }
    }

    /// <summary>
    /// The name of the provider's hosted web search as a source (<see cref="MentorHostedTools.WebSearch"/>): what
    /// <see cref="MentorOptions.IsTrustedContentSource"/> is asked, and the <c>Detail</c> of the decisions.
    /// </summary>
    internal const string WebSearch = "web-search";

    /// <summary>
    /// The conversation has read what <paramref name="source"/> returned: it is exposed to it, unless the option is off
    /// or the application trusts the source.
    /// </summary>
    internal static void Expose(MentorOptions options, MentorTurnContext? turn, string? source, ILogger logger)
    {
        if (!options.ConfirmWritesAfterUntrustedContent || turn is null || string.IsNullOrEmpty(source)) return;
        if (IsTrusted(options, source, logger)) return;
        turn.Expose(source);
    }

    /// <summary>
    /// What <paramref name="source"/> returned has been read during the turn: counted for BUG-306 whether the option is
    /// on or off, unless the application trusts the source; and, with the option on, the conversation is exposed to it
    /// (<see cref="Expose"/>). With the option off nothing else happens: no exposure, so no confirmation and nothing in
    /// the session.
    /// </summary>
    internal static void Read(MentorOptions options, MentorTurnContext? turn, string? source, ILogger logger)
    {
        if (turn is null || string.IsNullOrEmpty(source)) return;
        if (IsTrusted(options, source, logger)) return;
        turn.NoteUntrustedRead();
        if (options.ConfirmWritesAfterUntrustedContent) turn.Expose(source);
    }

    /// <summary>
    /// Whether <see cref="MentorOptions.IsUntrustedContentAction"/> says that what the action returns is content the
    /// application does not control. A predicate that throws says yes, and says so: the safe side is to ask.
    /// </summary>
    internal static bool IsUntrustedContentAction(MentorOptions options, string toolName, ILogger logger)
    {
        try
        {
            return options.IsUntrustedContentAction?.Invoke(toolName) == true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "[MentorAgent] IsUntrustedContentAction threw for '{Name}': what the action returns is taken as untrusted.",
                toolName);
            return true;
        }
    }

    /// <summary>At the start of a turn: the source the conversation of <paramref name="session"/> has read, if any.</summary>
    internal static void Load(MentorTurnContext? turn, AgentSession session)
    {
        if (turn is null) return;
        if (session.StateBag.TryGetValue<string>(SessionKey, out var source) && source is { Length: > 0 })
            turn.Expose(source);
    }

    /// <summary>At the end of a turn: the source this turn read, kept for the next ones.</summary>
    internal static void Save(MentorTurnContext? turn, AgentSession session)
    {
        if (turn?.ExposedBy is { } source) session.StateBag.SetValue(SessionKey, source);
    }
}

/// <summary>
/// Story 1788 — the answer of a remote agent the application does not trust exposes the conversation to it, as soon as
/// it starts to arrive.
/// </summary>
internal sealed class UntrustedContentChatClient(IChatClient inner, string source, MentorTurnContext turn)
    : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        turn.Expose(source);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            turn.Expose(source);
            yield return update;
        }
    }
}
