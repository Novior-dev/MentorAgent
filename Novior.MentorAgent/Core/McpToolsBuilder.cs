

using Novior.MentorAgent.Options;
using ModelContextProtocol.Client;

namespace Novior.MentorAgent.Core;

/// <summary>
/// Connects to external MCP (Model Context Protocol) servers configured in
/// <see cref="MentorOptions.McpServers"/> and exposes their tools as Level-1
/// tools for the coordinator — exactly like <c>[MentorAction]</c> methods.
///
/// Scoped — one instance per user session. Maintains open connections for the
/// lifetime of the session; all <see cref="McpClient"/> instances are disposed
/// when this service is disposed.
/// </summary>
internal sealed class McpToolsBuilder : IAsyncDisposable
{
    private readonly MentorOptions _options;
    private readonly IMentorStateService _stateService;
    private readonly MentorConfirmationBuilder _confirmations;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<McpToolsBuilder> _logger;
    // Sessions this scope owns — the per-session ones only. A shared session belongs to the pool
    // and outlives every scope that uses it.
    private readonly List<Mcp.IMcpSession> _ownedSessions = [];
    private readonly Mcp.McpClientPool? _pool;
    private readonly Mcp.IMcpSessionFactory _factory;
    private readonly Mcp.McpToolInventory? _inventory;

    private readonly HashSet<string> _readOnly = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _notReadOnly = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The tools of the last build whose server marks them <c>readOnlyHint: true</c>, from servers that
    /// need no confirmation. Tool filtering offers only those on a turn where no action matched (BUG-106).
    /// </summary>
    internal IReadOnlySet<string> ReadOnlyToolNames => _readOnly;

    /// <summary>
    /// The tools of the last build that a server does NOT mark read-only, or that need confirmation. A name in
    /// both sets — two servers sharing a tool name — is not offered on a turn that matched nothing.
    /// </summary>
    internal IReadOnlySet<string> NotReadOnlyToolNames => _notReadOnly;

    private readonly Dictionary<string, string> _serverOf = new(StringComparer.Ordinal);

    /// <summary>
    /// Story 1877 — the server of each tool of the last build, by the tool's name: the first server that offers a name,
    /// as the coordinator keeps the first tool of a name.
    /// </summary>
    internal IReadOnlyDictionary<string, string> ServerOfTool => _serverOf;

    private readonly Dictionary<string, string[]> _rolesOf = new(StringComparer.Ordinal);

    /// <summary>
    /// Story 760 — the roles of each tool of the last build that its server's <see cref="Models.MentorMcpServer.Tools"/>
    /// gives any, by the tool's name: those of the tool the coordinator keeps, the first server's, as
    /// <see cref="ServerOfTool"/>. A tool not in it requires none.
    /// </summary>
    internal IReadOnlyDictionary<string, string[]> RolesOfTool => _rolesOf;

    public McpToolsBuilder(
        IOptions<MentorOptions> options,
        IMentorStateService stateService,
        MentorConfirmationBuilder confirmations,
        ILoggerFactory loggerFactory,
        ILogger<McpToolsBuilder> logger,
        Mcp.McpClientPool? pool = null,
        Mcp.IMcpSessionFactory? factory = null,
        Mcp.McpToolInventory? inventory = null)
    {
        _options = options.Value;
        _stateService = stateService;
        _confirmations = confirmations;
        _loggerFactory = loggerFactory;
        _logger = logger;
        _pool = pool;
        _factory = factory ?? new Mcp.McpSessionFactory(loggerFactory);
        _inventory = inventory;
    }

    // ── Build ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Connects to all configured MCP servers and returns their tools as
    /// <see cref="AITool"/> instances ready to be added to the coordinator.
    ///
    /// Fires <see cref="IMentorStateService.NotifyMcpServerStatusChanged"/> for
    /// each server (connected = <c>true</c> on success, <c>false</c> on failure).
    /// </summary>
    public Task<List<AITool>> BuildAsync(CancellationToken ct = default) => BuildAsync(reserved: null, ct);

    /// <summary>
    /// BUG-246 — the tools of the configured servers, less those with a name <paramref name="reserved"/> holds, compared
    /// ignoring case: one of MentorAgent's own tools, a team's, an action of the application. A server's tool with such a
    /// name took the place of the coordinator's own tool, whose calls then reached the server without the application's
    /// policies, or marked that name as asking for a confirmation, or as only reading. It is left out before anything is
    /// registered for it, and a Warning names the server and the tool.
    /// </summary>
    public async Task<List<AITool>> BuildAsync(IReadOnlySet<string>? reserved, CancellationToken ct = default)
    {
        var tools = new List<AITool>();
        _readOnly.Clear();
        _notReadOnly.Clear();
        _serverOf.Clear();
        _rolesOf.Clear();

        if (_options.McpServers is not { Length: > 0 })
            return tools;

        // An entry that was renamed or re-pointed leaves a session behind, and an orphaned
        // stdio session is an orphaned child process.
        if (_pool is not null) await _pool.PruneAsync(_options.McpServers);

        foreach (var server in _options.McpServers)
        {
            try
            {
                // Shared servers come from the process-wide pool (one connection, one child
                // process); the rest are opened here and die with this scope, exactly as before.
                var shared = Mcp.McpServerIdentity.IsShared(server);
                Mcp.IMcpSession session;
                if (shared && _pool is not null)
                {
                    session = await _pool.GetOrConnectAsync(server, ct);
                }
                else
                {
                    session = await _factory.ConnectAsync(server, ct);
                    _ownedSessions.Add(session);
                }

                var mcpTools = session.Tools;
                int addedCount = 0;
                var rulesOf = RulesByName(server);
                var ruled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var found = new List<Mcp.McpToolInventory.Tool>();

                foreach (var tool in mcpTools)
                {
                    // Apply AllowedTools filter
                    if (server.AllowedTools is { Length: > 0 } &&
                        !server.AllowedTools.Contains(tool.Name, StringComparer.OrdinalIgnoreCase))
                        continue;

                    // Story 760 — the tool's own rules, by its name ignoring case; null follows the server.
                    var rules = rulesOf?.GetValueOrDefault(tool.Name);
                    if (rules is not null) ruled.Add(tool.Name);
                    var confirmed = rules?.RequiresConfirmation ?? server.RequiresConfirmation;

                    // BUG-246 — before any registration below: a name already taken is never the server's.
                    if (reserved is not null && reserved.Contains(tool.Name))
                    {
                        _logger.LogWarning(
                            "[MentorAgent:MCP] Server '{Name}' offers a tool named '{Tool}', a name MentorAgent or the " +
                            "application already uses: the server's tool is left out. Rename it on the server, or leave it " +
                            "out with the server's AllowedTools.",
                            server.Name, tool.Name);
                        continue;
                    }

                    // Roadmap #16 — MCP tools live outside the discovery cache, so a server marked
                    // RequiresConfirmation registers its tool names with the shared confirmation
                    // builder. From there they are gated exactly like a [MentorAction] confirmation,
                    // in both HITL modes. Story 760 — the tool's own rule decides, either way.
                    if (confirmed)
                        _confirmations.RegisterApprovalRequired(tool.Name);

                    tools.Add(tool);
                    if (_serverOf.TryAdd(tool.Name, server.Name)
                        && rules?.RequiredRoles is { Length: > 0 } roles)
                        _rolesOf[tool.Name] = roles;
                    found.Add(new(tool.Name, [.. rules?.RequiredRoles ?? []], confirmed, rules?.ReadOnly, tool.Description));
                    addedCount++;

                    // Story 760 — the application's word on reading wins over the server's readOnlyHint; a
                    // confirmation makes any read-only claim void, as for an action.
                    if (!confirmed && (rules?.ReadOnly ?? session.ReadOnlyToolNames.Contains(tool.Name)))
                        _readOnly.Add(tool.Name);
                    else
                        _notReadOnly.Add(tool.Name);
                }

                // Story 760 — a rule for a tool the server does not offer, or AllowedTools leaves out, is most often a
                // typo or a tool renamed on the server: it decides nothing, and says so once per connection.
                foreach (var name in rulesOf?.Keys.Where(n => !ruled.Contains(n)) ?? [])
                    _logger.LogWarning(
                        "[MentorAgent:MCP] Server '{Name}' has rules for a tool named '{Tool}' in its Tools, but does not " +
                        "offer such a tool, or its AllowedTools leaves it out: the rules have no effect.",
                        server.Name, name);

                // Story 760 slice C — what IMentorActionCatalog.GetMcpTools() lists for this server, until the next
                // connection to it finds something else.
                _inventory?.Record(server.Name, [.. found]);

                _stateService.NotifyMcpServerStatusChanged(server.Name, connected: true);
                _logger.LogInformation(
                    "[MentorAgent:MCP] Server '{Name}' connected — {Count} tool(s) registered{Gated}.",
                    server.Name, addedCount,
                    server.RequiresConfirmation ? " (human approval required)" : string.Empty);
            }
            catch (Exception ex)
            {
                _stateService.NotifyMcpServerStatusChanged(server.Name, connected: false);
                _logger.LogWarning(ex,
                    "[MentorAgent:MCP] Failed to connect to MCP server '{Name}'.", server.Name);
            }
        }

        return tools;
    }

    /// <summary>
    /// Story 760 — the server's <see cref="Models.MentorMcpServer.Tools"/> by name ignoring case, as
    /// <see cref="Models.MentorMcpServer.AllowedTools"/> is read: the configuration binder builds a map that minds case.
    /// Two names alike but for case stop the start in <see cref="MentorOptions.Validate"/>; here the first is kept.
    /// </summary>
    private static Dictionary<string, Models.MentorMcpToolRules>? RulesByName(Models.MentorMcpServer server)
    {
        if (server.Tools is not { Count: > 0 } tools) return null;
        var byName = new Dictionary<string, Models.MentorMcpToolRules>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, rules) in tools)
            if (!string.IsNullOrWhiteSpace(name) && rules is not null)
                byName.TryAdd(name, rules);
        return byName;
    }

    // ── Transport creation ─────────────────────────────────────────────────────

    // ── Dispose ────────────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        // Only what this scope owns. Disposing a pooled session here would close it for every
        // other session in the process — the bug pooling is supposed to avoid, inverted.
        foreach (var session in _ownedSessions)
        {
            try { await session.DisposeAsync(); }
            catch { /* best-effort */ }
        }
        _ownedSessions.Clear();
    }
}
