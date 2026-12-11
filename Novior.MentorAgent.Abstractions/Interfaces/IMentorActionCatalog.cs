namespace Novior.MentorAgent.Abstractions.Interfaces;

/// <summary>
/// The application's actions as MentorAgent sees them: every <c>[MentorAction]</c> of the coordinator, of the
/// specialists and of the team members, with who may run it, whether it asks for a confirmation, and where it is
/// published — for an administration page, or a check in the application's tests that nothing is published by
/// mistake. Registered by <c>AddMentorAgent()</c>; resolve it from the services.
///
/// <para>
/// It says what MentorAgent's own rules decide: the roles, the confirmation, the <c>RequiresApproval</c> predicate,
/// <c>McpCallerPrincipal</c>. An <see cref="IMentorActionPolicy"/> may still leave an action out for one user.
/// The tools of the MCP servers the application consumes are not among its actions: <see cref="GetMcpTools"/> lists
/// them. Those of an agent source are not in it. A member added to this interface in a later version comes with a
/// default implementation.
/// </para>
/// </summary>
public interface IMentorActionCatalog
{
    /// <summary>The actions, in the order discovery finds them; decided again at every call.</summary>
    IReadOnlyList<MentorActionInfo> GetActions();

    /// <summary>
    /// The places the application declares its actions in, one per source: a class read for its attributes, the actions
    /// registered in code for one class, then one per page with the names of the UI actions it declared since the
    /// application started (<see cref="MentorActionOrigins.Page"/>, within <see cref="MentorPageActionLimits"/>). Each
    /// lists the actions it gives and what it left out, and every action of <see cref="GetActions"/> names its own with
    /// <see cref="MentorActionInfo.RegistrationId"/>. A catalogue written before this member returns none.
    /// </summary>
    IReadOnlyList<MentorActionRegistration> GetRegistrations() => [];

    /// <summary>
    /// The pages of the application, for the AutoMentor (<c>options.AutoMentor.Enabled</c>; none when it is off), in the
    /// order first seen: the routes of the host's components, those a WebAssembly client sent, then those only the
    /// manifest of a scan has. Each with whether a scan read it and the elements it read. Structure only: never a value,
    /// a password field, card data, a hidden, disabled or excluded element. Decided again at every call, as clients
    /// send their pages. A catalogue written before this member returns none.
    /// </summary>
    IReadOnlyList<MentorPageInfo> GetPages() => [];

    /// <summary>
    /// The tools of the MCP servers the application consumes (<c>McpServers</c>), as MentorAgent offers them to the
    /// model, with the rules the library applies to each: server by server in the order of the configuration, and each
    /// server's in the order it gives them. Left out: a tool its server's <c>AllowedTools</c> leaves out, and one with
    /// the name of a tool of MentorAgent's or of an action of the application, which the library never offers.
    /// <para>
    /// A name that two servers give is listed with each, and the first in this list is the one the agent calls: the
    /// others are never offered. A server is listed once a session has connected to it, with the tools that connection
    /// found, until another connection finds others; a connection that fails keeps what the last one found. Before the
    /// first, it lists nothing. Decided again at every call. A catalogue written before this member returns none.
    /// </para>
    /// </summary>
    IReadOnlyList<MentorMcpToolInfo> GetMcpTools() => [];
}
