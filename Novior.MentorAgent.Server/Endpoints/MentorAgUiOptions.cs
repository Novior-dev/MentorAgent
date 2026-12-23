namespace Novior.MentorAgent.Server.Endpoints;

/// <summary>
/// The AG-UI endpoint's limits (<c>MapMentorAgentAgUi</c>, story 1326).
///
/// <para>
/// An AG-UI run carries the whole conversation in its <c>messages</c>, and the endpoint reads only the last user
/// message of it: what the model saw before stays on the server, in one scope per thread, as a SignalR connection keeps
/// one scope per connection. These values bound those scopes. A thread belongs to the signed-in caller who started it,
/// never to its <c>threadId</c> alone; an anonymous caller has no thread that outlives its run.
/// </para>
/// </summary>
public sealed class MentorAgUiOptions
{
    /// <summary>
    /// How long a thread's scope — its conversation, its MCP connections, its memory — is kept with no run. Past it the
    /// scope is closed and the next run on the same <c>threadId</c> starts a new conversation. Default: 20 minutes.
    /// </summary>
    public TimeSpan ThreadIdleTimeout { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>
    /// How many threads one signed-in caller keeps at once. A run on a new thread past it closes the caller's thread that
    /// has waited longest; when every one of them has a run in progress, the new run is refused with 429. Each thread can
    /// hold MCP processes open, which is why there is a bound. Default: 5.
    /// </summary>
    public int MaxThreadsPerCaller { get; set; } = 5;

    /// <summary>
    /// How long a confirmation raised in an AG-UI run waits for the resume that answers it. The run ends with an
    /// interrupt and the turn waits in its thread, with no request open; past this window the turn stops, as with Stop,
    /// the action does not run, and a resume is refused with 404. The interrupt carries the time as <c>expiresAt</c>.
    /// Story 1790 — also how long a front end's action, run in the client (<see cref="FrontEndActions"/>), waits for the
    /// run that carries its result: past this window the action failed, the turn goes on, and the result is refused with
    /// 404. Must be greater than zero. Default: 5 minutes.
    /// </summary>
    public TimeSpan ResumeWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Story 1790 — whether the run's <c>tools</c>, the actions a front end such as CopilotKit declares, become UI actions
    /// of the thread's page. On, each tool within the limits is an action of the page the run names, listed by
    /// <c>IMentorActionCatalog.GetRegistrations()</c> as <c>page:&lt;name&gt;</c>, and offered to the model only when the
    /// policies offer it, as a UI action of a page on the hub. Its name, its description and its parameters are the
    /// client's text, which the model reads: a policy can leave any of them out. A tool with the name of a tool the turn
    /// already offers is never offered (<c>agui.tool-name-taken</c>). Off, the run's <c>tools</c> and its
    /// <c>forwardedProps</c> are not read, as up to 1.8.0. Default: <see langword="false"/>.
    /// </summary>
    public bool FrontEndActions { get; set; }

    /// <summary>
    /// Story 1790 — whether the run's <c>context</c>, the data a front end such as CopilotKit declares
    /// (<c>useCopilotReadable</c>), reaches the model. On, each entry within the limits — at most 64, a description of 1
    /// to 128 characters, a value of at most 4,096, 16,384 in all — is written as one line of JSON in a block at the start
    /// of the user's last message, for that run only: never in the instructions, never in the stored conversation. It is
    /// the client's text, which the model reads as content and not as instructions, and the conversation is exposed to
    /// the source <c>ag-ui.context</c>: with <c>MentorOptions.ConfirmWritesAfterUntrustedContent</c> an action that writes
    /// asks for confirmation, unless <c>MentorOptions.IsTrustedContentSource</c> trusts that source. Not with
    /// service-managed history, nor with a pre-built agent as the coordinator: there the context is left out, and the
    /// log says so. Off, the run's <c>context</c> is not read, as up to 1.8.0. Default: <see langword="false"/>.
    /// </summary>
    public bool FrontEndContext { get; set; }

    /// <summary>
    /// Story 1790 — the page of the front end's actions when the run does not name one: the run names it in
    /// <c>forwardedProps.pageName</c> (CopilotKit's <c>properties</c>), and a name of 1 to 128 characters, not white space
    /// only and with no control or format character, is taken. The page's name comes from the client, as on the hub: a
    /// policy should not grant anything for a page's name alone. Read only with <see cref="FrontEndActions"/>. Must have
    /// the same shape. Default: <c>"ag-ui"</c>.
    /// </summary>
    public string PageName { get; set; } = "ag-ui";
}
