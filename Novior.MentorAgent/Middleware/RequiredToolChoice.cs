namespace Novior.MentorAgent.Middleware;

/// <summary>
/// Whether the first call of a turn may be <b>required</b> to call a tool (<see cref="ChatToolMode.RequireAny"/>).
/// <see cref="Options.MentorOptions.RequireLookupForRecordQuestions"/> and
/// <see cref="Options.MentorOptions.RequireActionForChangeRequests"/> require it: a record question must first read, a
/// complete change request must first call its action, a page request must first navigate.
///
/// <para>
/// Anthropic's client for Microsoft.Extensions.AI sends the required choice as <c>tool_choice: any</c>, which Claude
/// Opus 5.5, Sonnet 5.5, Fable 5.1 and 5.2 and Mythos 5.1 and 5.2 answer with 400: the turn failed on its first call.
/// There the request keeps only the tools it would have required, leaves the choice to the model
/// (<see cref="ChatToolMode.Auto"/>) and tells it, in the same request, to call one of them first (<see cref="Notice"/>).
/// </para>
///
/// <para>
/// The provider refuses when the chat client, the strong one or the agent names Anthropic
/// (<c>MentorOrchestrator.RequiredToolChoiceRefused</c>, as for the second attempt of an A2A request, BUG-271): the
/// coordinator's pipeline holds both models, and a request the router sends to the strong one carries the same options.
/// A client that names no provider, or another, keeps the required choice.
/// </para>
/// </summary>
internal sealed class RequiredToolChoice(Func<bool> refused, ILogger logger)
{
    private int _said;

    /// <summary>
    /// True when the provider accepts a required tool choice. Said once at Debug, the first time it does not: the
    /// options ask for a call the provider cannot be made to make.
    /// </summary>
    public bool Allowed()
    {
        if (!refused()) return true;
        if (Interlocked.Exchange(ref _said, 1) == 0)
            logger.LogDebug(
                "[MentorAgent] The provider is Anthropic, which does not accept a required tool choice on its latest models: a " +
                "request that must first call a tool declares only those tools and asks for the call instead of requiring it.");
        return false;
    }

    /// <summary>What the model is told when the call cannot be required: call one of <paramref name="tools"/> first.</summary>
    public static string Notice(IEnumerable<AITool> tools)
        => "This request needs a tool call first. Your first step now is a call to one of these tools, before any " +
           "text: " + string.Join(", ", tools.Select(t => t.Name)) + ".";
}
