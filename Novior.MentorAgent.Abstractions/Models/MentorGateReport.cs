namespace Novior.MentorAgent.Abstractions.Models;

/// <summary>
/// What <see cref="Interfaces.IMentorActionCatalog.EvaluateGateAsync"/> found: an entry for every action the gate
/// decides on the surface of the <see cref="MentorGateQuery"/>, and what it did not evaluate. More properties may be added.
/// </summary>
public sealed record MentorGateReport
{
    /// <summary>The surface evaluated, as the query named it.</summary>
    public required MentorActionSurface Surface { get; init; }

    /// <summary>
    /// The actions: the coordinator's, then the specialists' and the team members', in the order discovery finds them,
    /// then the tools of the MCP servers the application consumes, as <see cref="Interfaces.IMentorActionCatalog.GetMcpTools"/>
    /// lists them, the first of a name only.
    /// </summary>
    public IReadOnlyList<MentorGateEntry> Entries { get; init; } = [];

    /// <summary>
    /// What decides an offer or a call and was not evaluated, as the constants of <see cref="MentorGateNotEvaluated"/>:
    /// a decision that needs a message, a page or a call's arguments, and the tools nobody decides.
    /// </summary>
    public IReadOnlyList<string> NotEvaluated { get; init; } = [];
}
