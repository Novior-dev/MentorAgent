using System.Security.Claims;

namespace Novior.MentorAgent.Abstractions.Models;

/// <summary>
/// What <see cref="Interfaces.IMentorActionCatalog.EvaluateGateAsync"/> is asked: for which user, on which surface and
/// in which tenant the gate would offer the application's actions. The user is described, never signed in: MentorAgent
/// sets it as the user of no scope and runs no turn for it. More properties may be added.
/// </summary>
public sealed record MentorGateQuery
{
    /// <summary>
    /// The user, or <see langword="null"/> for nobody signed in. The gate reads what it reads of a signed-in user: whether
    /// its identity is authenticated, and <see cref="ClaimsPrincipal.IsInRole"/>. A principal built with the roles alone
    /// is enough. The application's governor and policies receive it as <see cref="MentorActionRequest.User"/>.
    /// </summary>
    public ClaimsPrincipal? User { get; init; }

    /// <summary>
    /// Where the calls would come from: the chat (<see cref="MentorActionSurface.InProcess"/>,
    /// <see cref="MentorActionSurface.Hub"/>, <see cref="MentorActionSurface.Sse"/>, <see cref="MentorActionSurface.AgUi"/>)
    /// or a task from another agent
    /// (<see cref="MentorActionSurface.A2A"/>). MentorAgent's MCP server (<see cref="MentorActionSurface.Mcp"/>) is not
    /// evaluated, and the report is <see langword="null"/>: it decides by rules of its own — the caller
    /// <c>McpCallerPrincipal</c> resolves, and what it publishes, without the actions that ask for a confirmation — in
    /// Novior.MentorAgent.Server, which the catalogue does not reach.
    /// </summary>
    public required MentorActionSurface Surface { get; init; }

    /// <summary>
    /// The tenant, as <c>IMentorTenant.Id</c> names it, when the application registers an <c>IMentorTenantResolver</c>:
    /// the one the governor and the policies read, as on a turn of that tenant. The resolver is not asked, and
    /// <see langword="null"/> is a turn without a tenant. Not read when the application serves a single tenant.
    /// </summary>
    public string? TenantId { get; init; }
}
