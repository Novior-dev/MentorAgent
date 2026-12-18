using Novior.MentorAgent.Middleware;

namespace Novior.MentorAgent.Core;

/// <summary>
/// Story 1879 — what the gate would offer one user on one surface (<see cref="IMentorActionCatalog.EvaluateGateAsync"/>),
/// by the code the gate runs, in its order: first what a session of the user would be given — the governance's answers
/// (<see cref="MentorActionGovernance.OfferAsync"/>), kept as the session keeps them — then what a turn of it would offer:
/// the rule of the roles (<see cref="MentorAgentUIMiddleware.RolesReason"/>), the policies' offer
/// (<see cref="MentorActionPolicies.CheckOfferAsync"/>) and the session's confirmation
/// (<see cref="MentorConfirmationBuilder.RequiresApproval(string, MethodInfo?)"/>).
///
/// <para>
/// In a scope of its own, which no turn uses and which ends with the evaluation: its gate and its confirmations are given
/// the governor's roles and confirmations and the MCP servers' tools, and the gate's own lookups read them back. The user
/// is never set: it is the requests' (<see cref="MentorActionRequest.User"/>) and the role rule's. Nothing is decided at
/// the gate, so no observer hears of it and nothing is written. Every request says
/// <see cref="MentorActionRequest.IsPreview"/>, with no session, no turn and no page.
/// </para>
/// </summary>
internal sealed class MentorGatePreview(
    MentorDiscoveryService discovery,
    MentorOptions options,
    IServiceProvider services,
    IReadOnlyList<(string Server, Mcp.McpToolInventory.Tool Tool)> mcpTools)
{
    /// <summary>What decides an offer or a call and is not evaluated, on every surface evaluated.</summary>
    private static readonly string[] s_notEvaluated =
    [
        MentorGateNotEvaluated.PageActions,
        MentorGateNotEvaluated.ToolFilter,
        MentorGateNotEvaluated.CallPolicies,
        MentorGateNotEvaluated.Guardrails,
        MentorGateNotEvaluated.LibraryTools,
        MentorGateNotEvaluated.AgentSources,
        MentorGateNotEvaluated.AutoApproval,
    ];

    /// <summary>
    /// One action or tool, as a session of the user would be built with it: who gives it, and what the governance
    /// answered — on, off or failed, and the description the model would read.
    /// </summary>
    private sealed record Candidate(
        string ToolName,
        MentorAgentKind AgentKind,
        string? AgentName,
        MethodDiscoveryInfo? Action,
        string? Server,
        GovernedOfferState State,
        string? Description);

    internal async ValueTask<MentorGateReport?> EvaluateAsync(MentorGateQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        // MentorAgent's MCP server decides by rules of its own (McpCallerPrincipal, what it publishes): not evaluated.
        if (query.Surface is not (MentorActionSurface.InProcess or MentorActionSurface.Hub or MentorActionSurface.Sse
                                  or MentorActionSurface.AgUi or MentorActionSurface.A2A))
            return null;

        await using var scope = services.CreateAsyncScope();
        var gate          = scope.ServiceProvider.GetRequiredService<MentorAgentUIMiddleware>();
        var confirmations = scope.ServiceProvider.GetRequiredService<MentorConfirmationBuilder>();
        var governance    = gate.Governance is { Any: true } registered ? registered : null;
        var policies      = gate.Policies is { Any: true } offering ? offering : null;

        // The query's tenant, as a turn of that tenant reads it. Entered in this method, it ends with it; with a single
        // tenant there is none to enter.
        var resolver = scope.ServiceProvider.GetService<IMentorTenantResolver>();
        var withTenant = !MentorTenantContext.IsSingleTenant(resolver);
        if (withTenant) MentorTenantContext.Enter(query.TenantId);

        // What a session gives the gate and its confirmations as it is built, read back by their own lookups.
        var actionRoles          = new Dictionary<MethodInfo, string[]>();
        var actionConfirmations  = new Dictionary<MethodInfo, MentorConfirmationChoice>();
        var mcpRoles             = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var mcpConfirmations     = new Dictionary<string, MentorConfirmationChoice>(StringComparer.Ordinal);
        var serverOf             = new Dictionary<string, string>(StringComparer.Ordinal);
        var serverRoles          = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (server, tool) in mcpTools)
        {
            // As McpToolsBuilder: every server's tool that asks for a confirmation; the server and the roles of the first.
            if (tool.Confirmed) confirmations.RegisterApprovalRequired(tool.Name);
            if (serverOf.TryAdd(tool.Name, server) && tool.RequiredRoles.Length > 0) serverRoles[tool.Name] = tool.RequiredRoles;
        }
        gate.SessionRoles                     = actionRoles;
        gate.McpServerOfTool                  = serverOf;
        gate.McpRolesOfTool                   = serverRoles;
        gate.McpSessionRoles                  = mcpRoles;
        confirmations.SessionConfirmations    = actionConfirmations;
        confirmations.McpSessionConfirmations = mcpConfirmations;

        MentorActionRequest Preview(MentorActionRequest request) => request with
        {
            Surface   = query.Surface,
            SessionId = null,
            TurnId    = null,
            PageName  = null,
            IsPreview = true,
        };

        // 1. The session: what the governance answers about each action and each tool, once.
        var coordinator = options.ChatClient is not null ? "main_coordinator" : options.Agent?.Name;
        var candidates = new List<Candidate>();

        async ValueTask GovernActionAsync(MethodDiscoveryInfo method, MentorAgentKind kind, string? agentName)
        {
            if (governance is null)
            {
                candidates.Add(new(method.ToolName, kind, agentName, method, null,
                    method.EnabledByDefault ? GovernedOfferState.On : GovernedOfferState.Off, method.ToolDescription));
                return;
            }

            var governed = await governance.OfferAsync(Preview(gate.OfferRequest(method, kind, agentName, query.User)),
                method.EnabledByDefault, describe: true, ct);
            var offered = method;
            if (governed.State == GovernedOfferState.On)
            {
                if (governed.Roles is { } given)
                {
                    actionRoles[method.Method] = given;
                    offered = offered with { RequiredRoles = given };
                }
                if (governed.Confirmation != MentorConfirmationChoice.Code) actionConfirmations[method.Method] = governed.Confirmation;
                if (governed.Description is { } text) offered = offered with { Description = text };
            }
            candidates.Add(new(method.ToolName, kind, agentName, method, null, governed.State, offered.ToolDescription));
        }

        var found = discovery.Discover();
        foreach (var method in found.Level1Methods)
            await GovernActionAsync(method, MentorAgentKind.Coordinator, coordinator);
        foreach (var agent in found.Level2Agents)
            foreach (var method in agent.Methods)
                await GovernActionAsync(method, MentorAgentKind.Specialist, agent.Attribute.Name);
        foreach (var team in found.Level3Teams)
            foreach (var member in team.Members)
                foreach (var method in member.Tools)
                    await GovernActionAsync(method, MentorAgentKind.TeamMember, member.Attribute.Role);

        // A name two servers give is the first server's (BUG-195), asked once.
        var asked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (server, tool) in mcpTools)
        {
            if (!asked.Add(tool.Name)) continue;
            var state = GovernedOfferState.On;
            if (governance is not null)
            {
                var governed = await governance.OfferAsync(
                    Preview(gate.McpOfferRequest(tool.Name, tool.Description, query.User, coordinator)),
                    enabledByDefault: true, describe: false, ct);
                state = governed.State;
                if (state == GovernedOfferState.On)
                {
                    if (governed.Roles is { } given) mcpRoles[tool.Name] = given;
                    if (governed.Confirmation != MentorConfirmationChoice.Code) mcpConfirmations[tool.Name] = governed.Confirmation;
                }
            }
            candidates.Add(new(tool.Name, MentorAgentKind.Coordinator, coordinator, null, server, state, tool.Description));
        }

        // 2. A turn: what it offers of each, and what a call would get.
        var entries = new List<MentorGateEntry>(candidates.Count);
        foreach (var candidate in candidates)
            entries.Add(await OfferAsync(candidate));

        return new MentorGateReport
        {
            Surface      = query.Surface,
            Entries      = entries,
            NotEvaluated = withTenant ? [.. s_notEvaluated, MentorGateNotEvaluated.TenantResolution] : s_notEvaluated,
        };

        async ValueTask<MentorGateEntry> OfferAsync(Candidate candidate)
        {
            var method = candidate.Action?.Method;
            var roles = gate.GetRequiredRoles(candidate.ToolName, method);
            var rolesFromOutside = method is not null ? actionRoles.ContainsKey(method) : mcpRoles.ContainsKey(candidate.ToolName);
            var confirms = confirmations.RequiresApproval(candidate.ToolName, method);
            var confirmsByCode = confirmations.CodeRequiresApproval(candidate.ToolName, method);

            MentorGateEntry Entry(MentorGateOutcome outcome, string reason, bool offered) => new()
            {
                ToolName                = candidate.ToolName,
                Provenance              = candidate.Server is null ? MentorActionProvenance.Application : MentorActionProvenance.McpServer,
                ProvenanceName          = candidate.Server,
                AgentKind               = candidate.AgentKind,
                AgentName               = candidate.AgentName,
                Offered                 = offered,
                Outcome                 = outcome,
                ReasonCode              = reason,
                RequiredRoles           = roles,
                RolesFromOutside        = rolesFromOutside,
                RequiresConfirmation    = confirms,
                ConfirmationFromOutside = confirms != confirmsByCode,
            };

            if (candidate.State == GovernedOfferState.Off)
                return Entry(MentorGateOutcome.Denied, MentorActionReasons.Disabled, offered: false);
            if (candidate.State == GovernedOfferState.Failed)
                return Entry(MentorGateOutcome.PolicyFailed, MentorActionReasons.GovernorFailed, offered: false);

            // The roles, as the turn leaves out what the user may not run and the gate refuses it.
            if (roles.Length > 0)
            {
                var reason = gate.HasAuthentication
                    ? MentorAgentUIMiddleware.RolesReason(roles, query.User)
                    : MentorActionReasons.AuthNotConfigured;
                if (reason != MentorActionReasons.Allowed) return Entry(MentorGateOutcome.Denied, reason, offered: false);
            }

            // The policies, asked about the application's actions and the servers' tools the turn offers, as it asks them.
            if (policies is not null && gate.IsApplicationAction(candidate.ToolName, candidate.AgentKind))
            {
                var check = await policies.CheckOfferAsync(Preview(gate.OfferRequest(candidate.ToolName, candidate.Description,
                    method, query.User, candidate.AgentName, candidate.AgentKind)), ct);
                if (check.Result == PolicyResult.Failed)
                    return Entry(MentorGateOutcome.PolicyFailed, check.ReasonCode ?? MentorActionReasons.PolicyException, offered: false);
                if (check.Result != PolicyResult.Proceed)
                    return Entry(MentorGateOutcome.Denied, check.ReasonCode ?? MentorActionReasons.NotAuthorized, offered: false);
            }

            // Offered. A call that asks for a confirmation asks the user; on a task from another agent nobody can answer.
            if (!confirms) return Entry(MentorGateOutcome.Allowed, MentorActionReasons.Allowed, offered: true);
            return query.Surface == MentorActionSurface.A2A
                ? Entry(MentorGateOutcome.Denied, MentorActionReasons.NobodyToConfirm, offered: true)
                : Entry(MentorGateOutcome.ConfirmationRequested, MentorActionReasons.Operator, offered: true);
        }
    }
}
