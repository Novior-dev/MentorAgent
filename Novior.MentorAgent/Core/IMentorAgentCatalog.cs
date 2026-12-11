namespace Novior.MentorAgent.Core;

/// <summary>
/// The agents of other systems the application uses, as MentorAgent knows them: those of
/// <see cref="MentorOptions.RemoteAgents"/>, then those an <see cref="IMentorAgentSource"/> declared remote in
/// <see cref="MentorAgentSourceResult.RemoteAgents"/>. For whoever governs the application from outside — a bridge
/// that keeps an application which talks to other systems out of some tasks, an administration page — without reading
/// the options. Registered by <c>AddMentorAgent()</c>; resolve it from the services.
/// <para>
/// An agent a source builds is remote only if the source says so: MentorAgent cannot tell an A2A agent the application
/// built from a local one. The agents of a source are listed after a session asked it for them, which is also what
/// <c>WarmUpAtStartup</c> does; from then on they stay listed until the application stops, within
/// <see cref="MentorRemoteAgentLimits.MaxPerSource"/> per source. A member added to this interface in a later version
/// comes with a default implementation.
/// </para>
/// </summary>
public interface IMentorAgentCatalog
{
    /// <summary>
    /// The remote agents: those of the options, in their order, then those the sources declared, by source and from
    /// the least to the most recently declared. Empty, never <see langword="null"/>, when there are none.
    /// </summary>
    IReadOnlyList<MentorRemoteAgentInfo> RemoteAgents { get; }
}

/// <summary>
/// An agent of another system the application uses: its name and the address of its agent card.
/// </summary>
/// <param name="Name">The agent's name, as the options or the source give it.</param>
/// <param name="Url">
/// The address of its agent card. In <see cref="IMentorAgentCatalog.RemoteAgents"/> only the scheme, the host, the port
/// and the path: the user name and password, the query and the fragment are left out, because an address can carry
/// a key. The headers of <see cref="MentorRemoteAgent.Headers"/> are never listed.
/// </param>
public sealed record MentorRemoteAgentInfo(string Name, string Url)
{
    /// <summary>
    /// Who declared it: <see langword="null"/> for <see cref="MentorOptions.RemoteAgents"/>, otherwise the full type
    /// name of the <see cref="IMentorAgentSource"/>, as in <see cref="MentorAgentSourceReport.Source"/>. Set by
    /// MentorAgent in <see cref="IMentorAgentCatalog.RemoteAgents"/>; a source need not set it.
    /// </summary>
    public string? Source { get; init; }
}

/// <summary>The limits of <see cref="IMentorAgentCatalog"/>.</summary>
public static class MentorRemoteAgentLimits
{
    /// <summary>
    /// The most remote agents listed for one source (<c>remote-agents.capped</c>). A source that declares a different
    /// agent for each session — by user or by tenant — has its least recently declared left out, and a warning in the
    /// log says so once for that source. Declaring an agent again makes it the most recent. The agents of the options
    /// do not count.
    /// </summary>
    public const int MaxPerSource = 100;
}
