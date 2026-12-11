namespace Novior.MentorAgent.Core;

/// <summary>
/// Story 1943 — the remote agents of the application (<see cref="IMentorAgentCatalog"/>): those of the options, read at
/// every call, and those the sources declared since the application started, written by the coordinator's build after
/// each <see cref="IMentorAgentSource.LoadAsync"/>. One list per source, from the least to the most recently declared,
/// within <see cref="MentorRemoteAgentLimits.MaxPerSource"/>: a source that declares an agent per user or per tenant
/// would otherwise make the list grow as long as the application runs.
/// </summary>
internal sealed class MentorAgentCatalog(IOptions<MentorOptions> options, ILogger<MentorAgentCatalog>? logger = null)
    : IMentorAgentCatalog
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, List<MentorRemoteAgentInfo>> _bySource = new(StringComparer.Ordinal);
    private readonly List<string> _sources = [];
    private readonly HashSet<string> _warnedCapped = new(StringComparer.Ordinal);
    private readonly HashSet<string> _warnedShape = new(StringComparer.Ordinal);

    public IReadOnlyList<MentorRemoteAgentInfo> RemoteAgents
    {
        get
        {
            var list = new List<MentorRemoteAgentInfo>();
            foreach (var remote in options.Value.RemoteAgents ?? [])
                if (remote is not null && !string.IsNullOrWhiteSpace(remote.Name) && Clean(remote.AgentCardUrl) is { } url)
                    list.Add(new MentorRemoteAgentInfo(remote.Name, url));

            lock (_lock)
                foreach (var source in _sources)
                    list.AddRange(_bySource[source]);
            return list;
        }
    }

    /// <summary>
    /// What <paramref name="source"/> declared remote this time. An agent declared again becomes the most recent, with
    /// its new address; nothing is taken away because a later call did not declare it, or because the source failed.
    /// </summary>
    internal void Declare(string source, IReadOnlyList<MentorRemoteAgentInfo>? declared)
    {
        if (declared is not { Count: > 0 }) return;

        lock (_lock)
        {
            if (!_bySource.TryGetValue(source, out var agents))
            {
                agents = [];
                _bySource[source] = agents;
                _sources.Add(source);
            }

            foreach (var agent in declared)
            {
                if (agent is null || string.IsNullOrWhiteSpace(agent.Name) || Clean(agent.Url) is not { } url)
                {
                    // The source is the host's code, but what it declares can come from anywhere: no name, no address.
                    if (_warnedShape.Add(source))
                        logger?.LogWarning(
                            "[MentorAgent] remote-agents.shape: the agent source {Source} declared a remote agent without a name, or without an absolute http or https address; it is not listed in IMentorAgentCatalog.RemoteAgents. This is written once for the source.",
                            source);
                    continue;
                }

                agents.RemoveAll(a => string.Equals(a.Name, agent.Name, StringComparison.Ordinal));
                agents.Add(new MentorRemoteAgentInfo(agent.Name, url) { Source = source });
            }

            if (agents.Count > MentorRemoteAgentLimits.MaxPerSource)
            {
                agents.RemoveRange(0, agents.Count - MentorRemoteAgentLimits.MaxPerSource);
                if (_warnedCapped.Add(source))
                    logger?.LogWarning(
                        "[MentorAgent] remote-agents.capped: the agent source {Source} declared more than {Max} remote agents; IMentorAgentCatalog.RemoteAgents lists the {Max} most recently declared. This is written once for the source.",
                        source, MentorRemoteAgentLimits.MaxPerSource, MentorRemoteAgentLimits.MaxPerSource);
            }
        }
    }

    /// <summary>
    /// The scheme, the host, the port and the path of an absolute http or https address; <see langword="null"/> for
    /// anything else. The user name and password, the query and the fragment never leave: an address can carry a key.
    /// </summary>
    internal static string? Clean(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
            : null;
}
