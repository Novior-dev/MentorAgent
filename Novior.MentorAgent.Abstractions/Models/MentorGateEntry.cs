namespace Novior.MentorAgent.Abstractions.Models;

/// <summary>
/// One action in a <see cref="MentorGateReport"/>: whether the gate would offer it to the user of the
/// <see cref="MentorGateQuery"/>, and why, as <see cref="MentorActionDecision"/> says it for a call. More properties may
/// be added.
/// </summary>
public sealed record MentorGateEntry
{
    /// <summary>The tool's technical name, as the model would call it (for example <c>cancel_order</c>).</summary>
    public required string ToolName { get; init; }

    /// <summary>
    /// Who provides the tool: the application (<see cref="MentorActionProvenance.Application"/>), or an MCP server it
    /// consumes (<see cref="MentorActionProvenance.McpServer"/>), named by <see cref="ProvenanceName"/>.
    /// </summary>
    public MentorActionProvenance Provenance { get; init; }

    /// <summary>The MCP server's <c>Name</c>, for one of its tools; otherwise <see langword="null"/>.</summary>
    public string? ProvenanceName { get; init; }

    /// <summary>Which kind of agent would be given the action: the coordinator, a specialist or a team member.</summary>
    public MentorAgentKind AgentKind { get; init; }

    /// <summary>The name of the agent that would be given the action, when it has one.</summary>
    public string? AgentName { get; init; }

    /// <summary>
    /// Whether the agent's model would be given the tool. An action that is offered may still be refused at the call:
    /// one that asks for a confirmation on a task from another agent (<see cref="MentorActionReasons.NobodyToConfirm"/>).
    /// </summary>
    public bool Offered { get; init; }

    /// <summary>What the gate would decide.</summary>
    public required MentorGateOutcome Outcome { get; init; }

    /// <summary>
    /// Why, as a code that stays the same from one version to the next: one of the constants of
    /// <see cref="MentorActionReasons"/>, as the gate gives it for a call.
    /// </summary>
    public required string ReasonCode { get; init; }

    /// <summary>The roles the action requires, any one of which is enough; empty when it requires none.</summary>
    public IReadOnlyList<string> RequiredRoles { get; init; } = [];

    /// <summary>Whether <see cref="RequiredRoles"/> are the <c>IMentorActionGovernor</c>'s, in place of the code's.</summary>
    public bool RolesFromOutside { get; init; }

    /// <summary>Whether a call asks the user to confirm it: what the code declares, or the governor's answer.</summary>
    public bool RequiresConfirmation { get; init; }

    /// <summary>Whether <see cref="RequiresConfirmation"/> is the <c>IMentorActionGovernor</c>'s, and not what the code says.</summary>
    public bool ConfirmationFromOutside { get; init; }
}
