namespace Novior.MentorAgent.Abstractions.Models;

/// <summary>
/// One tool of an MCP server the application consumes (<c>MentorOptions.McpServers</c>) as MentorAgent offers it to the
/// model, from <see cref="Interfaces.IMentorActionCatalog.GetMcpTools"/>: the server that gives it, and the rules the
/// library applies to a call by its name — the tool's own in <c>MentorMcpServer.Tools</c>, else its server's. More
/// properties may be added.
/// </summary>
public sealed record MentorMcpToolInfo
{
    /// <summary>The <c>Name</c> of the server in <c>McpServers</c> that gives the tool.</summary>
    public required string Server { get; init; }

    /// <summary>The tool's name, as the server gives it and the model calls it.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The roles the tool requires, any one of which is enough (<c>MentorMcpToolRules.RequiredRoles</c>): it is offered
    /// to, and runs for, only a user who holds one. Empty when it requires none.
    /// </summary>
    public IReadOnlyList<string> RequiredRoles { get; init; } = [];

    /// <summary>
    /// Whether a call asks for a confirmation now: the tool's <c>RequiresConfirmation</c>, else its server's, or the
    /// <c>RequiresApproval</c> predicate, with <c>RequireConfirmation</c> on. The gate decides it by the tool's name
    /// ignoring case, so a name that a server asks a confirmation for is confirmed whichever server's tool runs.
    /// </summary>
    public bool RequiresConfirmation { get; init; }

    /// <summary>
    /// Whether the application declares that the tool only reads (<c>MentorMcpToolRules.ReadOnly</c>) and nothing
    /// declares it confirmation-gated. The server's own <c>readOnlyHint</c> is not counted: it is the server's word,
    /// not the application's.
    /// </summary>
    public bool ReadOnly { get; init; }
}
