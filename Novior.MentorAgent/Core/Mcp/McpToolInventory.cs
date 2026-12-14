using System.Collections.Concurrent;

namespace Novior.MentorAgent.Core.Mcp;

/// <summary>
/// Story 760 slice C — what each MCP server the application consumes gave the last session that connected to it, for
/// <see cref="IMentorActionCatalog.GetMcpTools"/>: the tools the coordinator was offered, in the server's order, with
/// the rules of its entry. One per process: a server's tools are replaced by every connection that succeeds, and kept
/// when one fails.
/// </summary>
internal sealed class McpToolInventory
{
    /// <summary>
    /// A tool as its server's entry decides it: its roles, whether that entry asks for a confirmation (the tool's rule,
    /// else the server's) and the tool's own <see cref="Models.MentorMcpToolRules.ReadOnly"/>, null when it has none. Story
    /// 1879 — and the server's description of the tool, which the governor is asked with, for an evaluation of the gate.
    /// </summary>
    internal sealed record Tool(string Name, string[] RequiredRoles, bool Confirmed, bool? ReadOnly, string? Description = null);

    private readonly ConcurrentDictionary<string, Tool[]> _byServer = new(StringComparer.Ordinal);

    /// <summary>
    /// What a connection to <paramref name="server"/> found, in place of what the last one did. A server bound from
    /// configuration without a name is not recorded.
    /// </summary>
    internal void Record(string? server, Tool[] tools)
    {
        if (server is not null) _byServer[server] = tools;
    }

    /// <summary>What the last connection to <paramref name="server"/> found; none before the first.</summary>
    internal IReadOnlyList<Tool> Of(string? server)
        => server is not null && _byServer.TryGetValue(server, out var tools) ? tools : [];
}
