namespace Novior.MentorAgent.Server.Hubs;

/// <summary>
/// Story 1942 — how the hub's <c>AgentAnswering</c> message and the SSE <c>answering</c> frame write the kind of a
/// <see cref="MentorAnswerer"/>: the same words on both, in camel case, as a client in any language reads them.
/// </summary>
internal static class MentorAnswererWire
{
    internal static string Kind(MentorAnswererKind kind) => kind switch
    {
        MentorAnswererKind.Coordinator => "coordinator",
        MentorAnswererKind.Specialist  => "specialist",
        MentorAnswererKind.Remote      => "remote",
        MentorAnswererKind.TeamMember  => "teamMember",
        _                              => kind.ToString(),
    };
}
