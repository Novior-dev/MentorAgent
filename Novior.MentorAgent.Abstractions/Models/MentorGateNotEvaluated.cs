namespace Novior.MentorAgent.Abstractions.Models;

/// <summary>
/// The codes of <see cref="MentorGateReport.NotEvaluated"/>: what can still change an offer or a call, and that an
/// evaluation of the gate does not see. They stay the same from one version to the next; a new one comes only in a
/// minor version, and the CHANGELOG says so.
/// </summary>
public static class MentorGateNotEvaluated
{
    /// <summary>The UI actions, forms and recipes of a page: they depend on the page the user has open.</summary>
    public const string PageActions = "page-actions";

    /// <summary>
    /// Tool filtering (<c>ToolFilterMinScore</c>, <c>ToolFilterMaxTools</c>) and <c>RequireActionForChangeRequests</c>:
    /// they depend on the user's message.
    /// </summary>
    public const string ToolFilter = "tool-filter";

    /// <summary>
    /// What the policies decide about a call with its arguments: <c>IsAllowedAsync</c> at
    /// <see cref="MentorActionStage.Call"/>, and <c>BeforeActionAsync</c>, which may stop the call or ask for a confirmation.
    /// </summary>
    public const string CallPolicies = "call-policies";

    /// <summary>The guardrails, which judge the messages.</summary>
    public const string Guardrails = "guardrails";

    /// <summary>MentorAgent's own tools (<c>navigate_to</c>, <c>remember</c>…), offered on every turn and decided by nobody.</summary>
    public const string LibraryTools = "library-tools";

    /// <summary>The teams and agents of the application's agent sources, and the remote agents.</summary>
    public const string AgentSources = "agent-sources";

    /// <summary>
    /// In Native mode, an auto-approval rule of the agent framework, or the user's "don't ask again" in a session, which
    /// can let a call through without the confirmation the entry says it asks for.
    /// </summary>
    public const string AutoApproval = "auto-approval";

    /// <summary>The <c>IMentorTenantResolver</c>, which is not asked: the query's tenant is the one read.</summary>
    public const string TenantResolution = "tenant-resolution";
}
