using System.Runtime.CompilerServices;
using Novior.MentorAgent.Core;

namespace Novior.MentorAgent.Middleware;

/// <summary>
/// BUG-306 — keeps <see cref="MentorPromptBuilder.LeftRule"/> the last thing a specialist of this application reads.
/// The handoff workflow adds its own instructions after the agent's, so the rule that closes them was followed by the
/// workflow's text and then by the notices of the filters; measured live, a specialist did not follow it there. This
/// client moves the rule to the end of the request's instructions, and the clients inside it add their notices before it
/// (<see cref="MentorPromptBuilder.AppendKeepingLeftRuleLast"/>).
///
/// <para>
/// It sits inside the language client, which recognizes the built instructions by how the request's start, and outside
/// the role filters. A request without the rule is passed on untouched.
/// </para>
/// </summary>
internal sealed class LeftRuleLastChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => base.GetResponseAsync(messages, RuleLast(options), cancellationToken);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(messages, RuleLast(options), cancellationToken))
            yield return update;
    }

    private static ChatOptions? RuleLast(ChatOptions? options)
    {
        if (options?.Instructions is not { } instructions) return options;
        var moved = MentorPromptBuilder.WithLeftRuleLast(instructions);
        if (ReferenceEquals(moved, instructions)) return options;

        var copy = options.Clone();
        copy.Instructions = moved;
        return copy;
    }
}
