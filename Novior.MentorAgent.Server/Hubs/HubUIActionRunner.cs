using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Novior.MentorAgent.Middleware;

namespace Novior.MentorAgent.Server.Hubs;

/// <summary>
/// Story 1863 — a UI action run by a client of the hub that answers (<see cref="PageContextSnapshot.AnswersUIActions"/>).
/// The hub asks the client to run it (<c>UIActionRun</c>, with an id of the run) and the turn waits for the outcome,
/// which the client sends with <c>POST /mentor/ui-action-result</c>: over HTTP, because the hub takes a connection's
/// calls one at a time, and the turn waiting for the answer is one of them. The action is executed when the page ran it,
/// failed with the type the client sent when the page threw, and failed with a <see cref="TimeoutException"/> when no
/// answer comes in time. One per connection scope, bound by the hub to its connection, as <see cref="HubRecipeRunner"/>.
/// </summary>
internal sealed class HubUIActionRunner(IHubContext<MentorHub> hub) : IDisposable
{
    /// <summary>How long the turn waits for the client's answer.</summary>
    internal TimeSpan Answer { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The runs that wait for the client: null once the page ran the action, else the type it threw.</summary>
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<string?>> _runs = new();

    /// <summary>What became of an answer of the client.</summary>
    internal enum Answered
    {
        /// <summary>The run took it.</summary>
        Taken,

        /// <summary>No run of this connection waits for it: unknown, of another connection, or answered already.</summary>
        NoRun,
    }

    /// <summary>The runs that wait for the client, for the tests.</summary>
    internal IReadOnlyCollection<Guid> Waiting => [.. _runs.Keys];

    private string? _connectionId;

    /// <summary>Whether a hub connection owns this scope.</summary>
    internal bool IsBound => _connectionId is not null;

    internal void Bind(string connectionId) => _connectionId = connectionId;

    /// <summary>
    /// Asks the client to run the action <paramref name="name"/> and waits for its answer. Throws
    /// <see cref="MentorUIActionClientException"/> when the page threw, <see cref="TimeoutException"/> when no answer
    /// comes within <see cref="Answer"/>, and <see cref="OperationCanceledException"/> when the turn is stopped or the
    /// connection closes while it waits.
    /// </summary>
    internal async Task RunAsync(string name, string? parameterJson)
    {
        if (_connectionId is not { } connection)
            throw new InvalidOperationException("No client to run the UI action in.");

        // The id is the server's, random, and answered once: the client cannot choose or reuse it.
        var id = Guid.NewGuid();
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _runs[id] = answer;
        try
        {
            await hub.Clients.Client(connection).SendAsync("UIActionRun", id.ToString(), name, parameterJson).ConfigureAwait(false);
            if (await answer.Task.WaitAsync(Answer).ConfigureAwait(false) is { } clientType)
                throw new MentorUIActionClientException(clientType);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The browser did not answer the UI action within {Answer.TotalSeconds:0} s.");
        }
        finally
        {
            _runs.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// The client's answer to the run <paramref name="id"/>: the page ran the action (<paramref name="ok"/>), or threw
    /// an exception of the type <paramref name="clientType"/>.
    /// </summary>
    internal Answered Complete(Guid id, bool ok, string? clientType)
        => _runs.TryRemove(id, out var run) && run.TrySetResult(ok ? null : clientType ?? "Exception")
            ? Answered.Taken
            : Answered.NoRun;

    /// <summary>
    /// The user stopped the turn (<c>POST /mentor/cancel</c>): an action still waiting for the browser ends at once. The
    /// turn's token is already cancelled, and the gate records the action as stopped.
    /// </summary>
    internal void CancelWaiting()
    {
        foreach (var id in _runs.Keys)
            if (_runs.TryRemove(id, out var run))
                run.TrySetCanceled();
    }

    /// <summary>The connection is gone: an action that still waits ends at once, as one stopped.</summary>
    public void Dispose() => CancelWaiting();
}
