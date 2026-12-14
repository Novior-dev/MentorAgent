using System.Security.Claims;

namespace Novior.MentorAgent.Abstractions.Models;

/// <summary>
/// What an <see cref="Interfaces.IMentorActionPolicy"/> is asked about: one action, for one user, at one
/// <see cref="Stage"/>. <see cref="ToolName"/> means what it means on <see cref="MentorActionDecision"/>. More
/// properties may be added.
/// </summary>
public sealed record MentorActionRequest
{
    /// <summary>Whether MentorAgent is deciding what to offer, or a call is about to run.</summary>
    public required MentorActionStage Stage { get; init; }

    /// <summary>The tool's technical name, as the model or the MCP client calls it (for example <c>cancel_order</c>).</summary>
    public required string ToolName { get; init; }

    /// <summary>
    /// The action's description, as the model reads it; <see langword="null"/> when it has none. The
    /// <c>IMentorActionGovernor</c>'s when it gives one, except on a call to the MCP server, which carries the code's; a
    /// question to the governor itself carries the code's.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// The arguments of the call, by parameter name, with the values the model or the MCP client sent — in general
    /// a <c>System.Text.Json.JsonElement</c> each. They come from the model and nothing has checked them: read them
    /// as you would read a request's body. <see langword="null"/> at <see cref="MentorActionStage.Offer"/>.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? Arguments { get; init; }

    /// <summary>
    /// The signed-in user, or <see langword="null"/> when nobody is. Read for every action, those that require no
    /// role too. On the MCP server, the caller <c>McpCallerPrincipal</c> resolves, else the request's user.
    /// </summary>
    public ClaimsPrincipal? User { get; init; }

    /// <summary>Where the call comes from.</summary>
    public required MentorActionSurface Surface { get; init; }

    /// <summary>
    /// Which kind of agent asks for the action; <see langword="null"/> on the MCP server, where the caller names
    /// the tool itself.
    /// </summary>
    public MentorAgentKind? AgentKind { get; init; }

    /// <summary>The name of the agent that asks for the action, when it has one.</summary>
    public string? AgentName { get; init; }

    /// <summary>
    /// The session's opaque id, as on <see cref="MentorActionDecision.SessionId"/>; <see langword="null"/> in an
    /// evaluation of the gate (<see cref="IsPreview"/>), which has no session.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>The turn's opaque id, as on <see cref="MentorActionDecision.TurnId"/>; <see langword="null"/> on the MCP server.</summary>
    public string? TurnId { get; init; }

    /// <summary>The id of the call, as on <see cref="MentorActionDecision.CallId"/>; <see langword="null"/> at <see cref="MentorActionStage.Offer"/>.</summary>
    public string? CallId { get; init; }

    /// <summary>
    /// The page the user is on, as the page named it with <c>IMentorPageContext.SetPageName</c>;
    /// <see langword="null"/> when no page set one, on the MCP server and in a task from another agent.
    /// </summary>
    public string? PageName { get; init; }

    /// <summary>
    /// Whether the action is one of the application's (<see cref="MentorActionKind.Server"/>) or a UI action the page
    /// declared (<see cref="MentorActionKind.UI"/>), which <see cref="PageName"/> then names. Two actions of one name, one
    /// of each kind, are told apart by this.
    /// </summary>
    public MentorActionKind Kind { get; init; }

    /// <summary>
    /// Who provides the tool: the application, an MCP server it consumes, or MentorAgent itself, with
    /// <see cref="ProvenanceName"/> naming the provider when there is one. A policy can be stricter with what the
    /// application does not provide itself. Every request MentorAgent makes says it;
    /// <see cref="MentorActionProvenance.Unknown"/>, the default of a request built by hand, is to be treated as not
    /// trusted, and so is a value added in a later version.
    /// <para>
    /// The <c>IMentorActionGovernor</c> is asked about the tools of the MCP servers the application consumes too, with
    /// <see cref="MentorActionProvenance.McpServer"/>: a governor that decides by the tool's name alone checks this first,
    /// or its answer for a name reaches a server's tool of that name.
    /// </para>
    /// </summary>
    public MentorActionProvenance Provenance { get; init; }

    /// <summary>
    /// The provider's name, when <see cref="Provenance"/> has one: for <see cref="MentorActionProvenance.McpServer"/>, the
    /// server's <c>Name</c> in <c>MentorOptions.McpServers</c>. <see langword="null"/> otherwise.
    /// </summary>
    public string? ProvenanceName { get; init; }

    /// <summary>
    /// The roles the action requires, any one of which is enough; empty when it requires none. The
    /// <c>IMentorActionGovernor</c>'s when it gives them; a question to the governor itself carries the code's.
    /// </summary>
    public IReadOnlyList<string> RequiredRoles { get; init; } = [];

    /// <summary>
    /// Whether the action asks for a confirmation of its own: <c>[MentorAction(RequiresConfirmation = true)]</c>, the
    /// <c>RequiresApproval</c> predicate, or an approval-required MCP server — with <c>RequireConfirmation</c> on. The
    /// <c>IMentorActionGovernor</c>'s answer when it gives one; a question to the governor itself carries the code's.
    /// </summary>
    public bool RequiresConfirmation { get; init; }

    /// <summary>
    /// Whether nothing will run: the question comes from an evaluation of the gate
    /// (<see cref="Interfaces.IMentorActionCatalog.EvaluateGateAsync"/>), which asks what would be offered to a user
    /// without a turn, a session or a call. Always at <see cref="MentorActionStage.Offer"/>, with no
    /// <see cref="SessionId"/> and no <see cref="TurnId"/>. Answer it as for a real offer, so the evaluation says what the
    /// gate would do, but with no effect of its own: a governor or a policy that receives it counts nothing towards a
    /// limit, writes no audit entry and sends no notification. MentorAgent cannot check that; it only says so.
    /// </summary>
    public bool IsPreview { get; init; }

    /// <summary>
    /// The services of the conversation's scope — the circuit, the hub connection, the request, the A2A task; on the
    /// MCP server, the request's — for a scoped service of the application. Never the application's root services.
    /// </summary>
    public required IServiceProvider Services { get; init; }
}
