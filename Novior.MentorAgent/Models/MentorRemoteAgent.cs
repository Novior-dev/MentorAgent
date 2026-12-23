namespace Novior.MentorAgent.Models;

/// <summary>
/// Configuration for a remote A2A (Agent-to-Agent) agent that MentorAgent
/// will connect to as a consumer. Remote agents appear in the Handoff workflow
/// just like local <c>[MentorAgent]</c> classes.
///
/// Usage:
/// <code>
/// options.RemoteAgents = [
///     new MentorRemoteAgent {
///         Name = "InventoryAgent",
///         Description = "Manages warehouse and inventory operations",
///         AgentCardUrl = "https://inventory.example.com"
///     }
/// ];
/// </code>
/// </summary>
public sealed class MentorRemoteAgent
{
    /// <summary>
    /// Name of the remote agent — used as the Handoff target name.
    /// Must be unique within the agent configuration.
    /// </summary>
    public required string Name { get; set; }

    /// <summary>
    /// Human-readable description of what this agent does.
    /// Injected into the coordinator's system prompt so the AI knows when to route to it.
    /// </summary>
    public required string Description { get; set; }

    /// <summary>
    /// Base URL of the remote A2A agent (e.g. <c>https://inventory.example.com</c>).
    /// The SDK automatically appends <c>/.well-known/agent-card.json</c> to discover
    /// the agent's capabilities and communication endpoints.
    /// Do NOT include the <c>/.well-known/agent-card.json</c> path — pass only the base URL.
    /// </summary>
    public required string AgentCardUrl { get; set; }

    /// <summary>
    /// Optional authorization headers to include in A2A requests
    /// (e.g. Bearer tokens, API keys).
    /// <code>
    /// Headers = new Dictionary&lt;string, string&gt; {
    ///     ["Authorization"] = $"Bearer {apiKey}"
    /// }
    /// </code>
    /// They are sent only to the scheme, host and port of <see cref="AgentCardUrl"/>, or to a host in
    /// <see cref="AllowedHosts"/>: an interface the agent's card announces anywhere else is not used, and redirects are
    /// not followed. A card that answers with a redirect is reported with the address it names.
    /// </summary>
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>
    /// Other hosts the agent's card may announce for its interfaces, and that then receive the agent's requests and
    /// <see cref="Headers"/>. Each entry is a host (<c>"a2a.example.com"</c>, any port) or a host and port
    /// (<c>"a2a.example.com:8443"</c>), without a scheme or a path, compared without regard to case. A listed host is
    /// used over https only; plain http only when the host is loopback. When the list is <c>null</c> or empty, only
    /// the scheme, host and port of <see cref="AgentCardUrl"/> are used, which is what a card normally announces.
    /// <code>
    /// AllowedHosts = ["a2a.inventory.example.com"]
    /// </code>
    /// </summary>
    public string[]? AllowedHosts { get; set; }
}
