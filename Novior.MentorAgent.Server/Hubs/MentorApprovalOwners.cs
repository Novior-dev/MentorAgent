using System.Collections.Concurrent;

namespace Novior.MentorAgent.Server.Hubs;

/// <summary>
/// Which SignalR connection raised each pending HITL confirmation (BUG-058).
///
/// <para>
/// <c>MentorApprovalStore</c> in the core is keyed by <see cref="Guid"/> alone, which is right for
/// it — the core has no notion of a connection. But <c>POST /mentor/approve</c> then had nothing to
/// check a caller against, so anyone who learned an action id could approve a gated, destructive
/// action its owner had not answered, or deny one they wanted. The action id shares the connection
/// id's weakness: the documented client sends it in a query string, so it reaches access logs,
/// proxy logs and browser history on the way back.
/// </para>
///
/// <para>
/// This map lives in the <b>Server</b> package, not the core, precisely because the thing it knows
/// is transport-shaped. With the connection in hand the endpoint reuses the same ownership check
/// <c>/mentor/session</c> uses, against the principal that opened it.
/// </para>
///
/// <para>
/// A confirmation raised on an SSE request never passes through a hub connection: it is kept apart,
/// with the principal of that request, for as long as the request runs (BUG-314). An action id that
/// is in neither map has no owner to check — an in-process Blazor Server one. It keeps today's
/// behaviour rather than failing closed, which would break HITL for every such host.
/// </para>
/// </summary>
public sealed class MentorApprovalOwners
{
    private readonly ConcurrentDictionary<Guid, string> _byAction = new();

    /// <summary>Records that <paramref name="connectionId"/> raised <paramref name="actionId"/>.</summary>
    public void Record(Guid actionId, string connectionId) => _byAction[actionId] = connectionId;

    /// <summary>The connection that raised it, or <see langword="null"/> when nothing recorded one.</summary>
    public string? ConnectionFor(Guid actionId)
        => _byAction.TryGetValue(actionId, out var id) ? id : null;

    /// <summary>Forgets one entry once it has been answered.</summary>
    public void Forget(Guid actionId) => _byAction.TryRemove(actionId, out _);

    /// <summary>
    /// Forgets everything a dropped connection had pending. Without this the map grows for the life
    /// of the process — a confirmation that is never answered would otherwise leak an entry per
    /// abandoned turn.
    /// </summary>
    public void ForgetConnection(string connectionId)
    {
        foreach (var pair in _byAction)
            if (pair.Value == connectionId)
                _byAction.TryRemove(pair.Key, out _);
    }

    // BUG-314 — the confirmations raised on an SSE request, and the principal of that request. They never pass through a
    // hub connection, so they have no connection to look up: the request's principal is kept instead, for as long as
    // the request runs, and /mentor/approve checks it the way it checks a connection's.
    private readonly ConcurrentDictionary<Guid, System.Security.Claims.ClaimsPrincipal> _sse = new();

    /// <summary>An SSE request of <paramref name="owner"/> raised <paramref name="actionId"/>.</summary>
    internal void RecordSse(Guid actionId, System.Security.Claims.ClaimsPrincipal owner) => _sse[actionId] = owner;

    /// <summary>The principal of the SSE request that raised it, or <see langword="null"/> when no SSE request did.</summary>
    internal System.Security.Claims.ClaimsPrincipal? SseOwnerOf(Guid actionId)
        => _sse.TryGetValue(actionId, out var owner) ? owner : null;

    /// <summary>Forgets an SSE confirmation once its request has ended, and its turn with it.</summary>
    internal void ForgetSse(Guid actionId) => _sse.TryRemove(actionId, out _);

    // Story 1326 — the confirmations raised in an AG-UI run. They are answered only by the resume of their own thread,
    // which checks their owner there; /mentor/approve refuses them with 404, before anything is answered. While one is
    // marked its turn still waits, so the mark goes only once nothing waits.
    private readonly ConcurrentDictionary<Guid, byte> _agUi = new();

    /// <summary>An AG-UI run raised <paramref name="actionId"/>: only its resume answers it.</summary>
    internal void MarkAgUi(Guid actionId) => _agUi[actionId] = 0;

    /// <summary>Whether <paramref name="actionId"/> was raised in an AG-UI run and may still wait for its resume.</summary>
    internal bool IsAgUi(Guid actionId) => _agUi.ContainsKey(actionId);

    /// <summary>Forgets an AG-UI confirmation once nothing waits for it.</summary>
    internal void ForgetAgUi(Guid actionId) => _agUi.TryRemove(actionId, out _);
}
