namespace Novior.MentorAgent.Abstractions.Models;

/// <summary>What kind of agent a <see cref="MentorAnswerer"/> is.</summary>
public enum MentorAnswererKind
{
    /// <summary>The assistant itself, answering with no other agent.</summary>
    Coordinator,

    /// <summary>A specialist of the application (<c>[MentorAgent]</c>, or an agent of an agent source).</summary>
    Specialist,

    /// <summary>
    /// An agent of another system: one of <c>MentorOptions.RemoteAgents</c>, or one an agent source declared remote.
    /// </summary>
    Remote,

    /// <summary>A member of a team (<c>[MentorTeam]</c>) taking part in its discussion.</summary>
    TeamMember,
}

/// <summary>
/// Who is answering in this turn, raised by <see cref="Interfaces.IMentorStateService.OnAgentAnswering"/> once for each
/// agent, in the order they answer. When the assistant delegates, the reply the user reads is still written by the
/// assistant, with what the specialist, the remote agent or the team gave it: this says where the answer comes from.
/// More properties may be added.
/// </summary>
/// <param name="Kind">The kind of agent.</param>
/// <param name="Name">The agent's name, as the application or the remote system gives it.</param>
public sealed record MentorAnswerer(MentorAnswererKind Kind, string Name)
{
    /// <summary>The team's name, for a <see cref="MentorAnswererKind.TeamMember"/>; otherwise <see langword="null"/>.</summary>
    public string? Team { get; init; }
}
