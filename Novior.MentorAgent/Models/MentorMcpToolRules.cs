namespace Novior.MentorAgent.Models;

/// <summary>
/// The rules of one tool of an MCP server, by its name in <see cref="MentorMcpServer.Tools"/>: who may use it, whether the
/// user confirms first, and whether it only reads. Every rule left <see langword="null"/> follows the server, as before
/// the map existed.
///
/// <code>
/// new MentorMcpServer {
///     Name = "weather",
///     ServerUrl = "https://weather.example.com/mcp",
///     Tools = new Dictionary&lt;string, MentorMcpToolRules&gt; {
///         ["get_forecast"] = new() { RequiredRoles = ["Operator"], ReadOnly = true },
///         ["delete_alert"] = new() { RequiresConfirmation = true },
///     },
/// }
/// </code>
///
/// <para>
/// In configuration the same map is <c>MentorAgent:McpServers:&lt;i&gt;:Tools:&lt;tool name&gt;</c>, for example
/// <c>MentorAgent:McpServers:0:Tools:get_forecast:RequiredRoles:0 = Operator</c>.
/// </para>
/// </summary>
public sealed class MentorMcpToolRules
{
    /// <summary>
    /// The roles the tool requires, any one of which is enough, as <c>[MentorAction(RequiredRoles = …)]</c>: the tool is
    /// not offered to a user who holds none of them, and a call is checked again when it arrives. <see langword="null"/>
    /// or empty requires none.
    /// </summary>
    public string[]? RequiredRoles { get; set; }

    /// <summary>
    /// Whether the user confirms before the tool runs. <see langword="null"/> follows
    /// <see cref="MentorMcpServer.RequiresConfirmation"/>; <see langword="true"/> or <see langword="false"/> decides for
    /// this tool alone, either way: <see langword="false"/> on a server that requires confirmation lets this tool run
    /// without asking, and the server's other tools still ask.
    /// </summary>
    public bool? RequiresConfirmation { get; set; }

    /// <summary>
    /// Whether the tool only reads. <see langword="null"/> follows the server's <c>readOnlyHint</c>, which is the server's
    /// word, not the application's. A read-only tool that requires no role may run in a turn whose question matched no
    /// action, where tools that may change something are withheld, and may be the lookup a record question must make
    /// (<see cref="Novior.MentorAgent.Options.MentorOptions.RequireLookupForRecordQuestions"/>). A tool that requires confirmation is never
    /// treated as read-only.
    /// </summary>
    public bool? ReadOnly { get; set; }
}
