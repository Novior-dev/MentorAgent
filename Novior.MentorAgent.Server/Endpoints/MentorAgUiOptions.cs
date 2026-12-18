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
    /// Must be greater than zero. Default: 5 minutes.
    /// </summary>
    public TimeSpan ResumeWindow { get; set; } = TimeSpan.FromMinutes(5);
}
