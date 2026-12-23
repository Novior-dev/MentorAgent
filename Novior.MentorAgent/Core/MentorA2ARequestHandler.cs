using System.Runtime.CompilerServices;
using A2A;

namespace Novior.MentorAgent.Core;

/// <summary>
/// The A2A SDK's request handler, with what MentorAgent adds in front of it: a task is its caller's (BUG-322), and
/// <c>tasks/cancel</c> stops the task's turn first (BUG-199).
///
/// <para>
/// The SDK keeps every task of the process in one store and asks nobody who is calling, so any caller listed, read,
/// followed and stopped the tasks of all the others. Here a caller that names a task of somebody else is answered as
/// for one that does not exist, and a list has only the caller's own.
/// </para>
///
/// <para>
/// On <c>tasks/cancel</c> the SDK cancels the token of the task's turn first and calls
/// <see cref="MentorAgentA2AHandler.CancelAsync"/> only after. A call in progress was then stopped before anything
/// said why, and its decision read <c>session-ended</c>, as when a connection closes. Here the turn is stopped as Stop
/// stops it — its decisions read <c>stop</c> — and then the SDK goes on.
/// </para>
///
/// <para>
/// From A2A 1.0.0-preview4 every request carries the transport's <see cref="A2ARequestContext"/> (null when the
/// request negotiated no extension): it is handed on to the SDK with the cancellation token, never dropped.
/// </para>
/// </summary>
internal sealed class MentorA2ARequestHandler(
    IA2ARequestHandler sdk, MentorAgentA2AHandler agent, ITaskStore tasks, IMentorHttpUser? httpUser)
    : IA2ARequestHandler, IAsyncDisposable
{
    public Task<AgentTask> CancelTaskAsync(CancelTaskRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => ForItsOwnerAsync(request.Id, id => request.Id = id,
            () => StopAndCancelAsync(request, requestContext, cancellationToken), cancellationToken);

    private async Task<AgentTask> StopAndCancelAsync(CancelTaskRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken)
    {
        // A task whose turn runs here is cancelled by MentorAgent: the turn stops as with Stop, and its execution returns
        // and ends the task Canceled (MentorAgentA2AHandler). From A2A 1.0.0-preview4 the SDK's own tasks/cancel waits for
        // the execution to end, and then finds the task already Canceled; so the cancel is answered with the task once
        // it is. The SDK cancels only a task with no turn here, or one that did not end Canceled in time.
        if (agent.StopByCaller(request.Id))
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(CanceledWait);
            try
            {
                while (true)
                {
                    var task = await sdk.GetTaskAsync(new GetTaskRequest { Id = request.Id }, requestContext, wait.Token);
                    if (task.Status.State == TaskState.Canceled) return task;
                    if (task.Status.State.IsTerminal()) break;   // it ended otherwise first: the SDK says it cannot be cancelled
                    await Task.Delay(10, wait.Token);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Not Canceled in time: the SDK's tasks/cancel does it.
            }
        }
        return await sdk.CancelTaskAsync(request, requestContext, cancellationToken);
    }

    /// <summary>How long a cancel waits for a stopped turn to end its task Canceled: well under a caller's own wait.</summary>
    private static readonly TimeSpan CanceledWait = TimeSpan.FromSeconds(1);

    public Task<SendMessageResponse> SendMessageAsync(SendMessageRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => ForItsOwnerAsync(request.Message?.TaskId, id => request.Message!.TaskId = id,
            () => sdk.SendMessageAsync(request, requestContext, cancellationToken), cancellationToken);

    public IAsyncEnumerable<StreamResponse> SendStreamingMessageAsync(SendMessageRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => StreamForItsOwnerAsync(request.Message?.TaskId, id => request.Message!.TaskId = id,
            ct => sdk.SendStreamingMessageAsync(request, requestContext, ct), cancellationToken);

    public Task<AgentTask> GetTaskAsync(GetTaskRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => ForItsOwnerAsync(request.Id, id => request.Id = id,
            () => sdk.GetTaskAsync(request, requestContext, cancellationToken), cancellationToken);

    public IAsyncEnumerable<StreamResponse> SubscribeToTaskAsync(SubscribeToTaskRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => StreamForItsOwnerAsync(request.Id, id => request.Id = id,
            ct => sdk.SubscribeToTaskAsync(request, requestContext, ct), cancellationToken);

    // Push notifications are off unless the host turns them on in the card it registered, and the SDK then refuses these
    // four for every task. Turned on, a webhook on a task that has ended is sent the whole task at once.

    public Task<TaskPushNotificationConfig> CreateTaskPushNotificationConfigAsync(TaskPushNotificationConfig config, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => ForItsOwnerAsync(config.TaskId, id => config.TaskId = id,
            () => sdk.CreateTaskPushNotificationConfigAsync(config, requestContext, cancellationToken), cancellationToken);

    public Task<TaskPushNotificationConfig> GetTaskPushNotificationConfigAsync(GetTaskPushNotificationConfigRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => ForItsOwnerAsync(request.TaskId, id => request.TaskId = id,
            () => sdk.GetTaskPushNotificationConfigAsync(request, requestContext, cancellationToken), cancellationToken);

    public Task<ListTaskPushNotificationConfigsResponse> ListTaskPushNotificationConfigsAsync(ListTaskPushNotificationConfigsRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => ForItsOwnerAsync(request.TaskId, id => request.TaskId = id,
            () => sdk.ListTaskPushNotificationConfigsAsync(request, requestContext, cancellationToken), cancellationToken);

    public Task DeleteTaskPushNotificationConfigAsync(DeleteTaskPushNotificationConfigRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => ForItsOwnerAsync(request.TaskId, id => request.TaskId = id,
            async () =>
            {
                await sdk.DeleteTaskPushNotificationConfigAsync(request, requestContext, cancellationToken);
                return true;
            }, cancellationToken);

    // ── A task is its caller's (BUG-322) ───────────────────────────────────────

    /// <summary>
    /// The caller's own tasks, and how many they are. The SDK lists the tasks of every caller, so it is not asked: its
    /// store is read here, and its checks of the request are made here in its order and its words. A caller that cannot
    /// be told from another (<see cref="A2ATaskOwner"/>) has no list.
    /// </summary>
    public async Task<ListTasksResponse> ListTasksAsync(ListTasksRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        if (request.PageSize is < 1 or > 100)
            throw new A2AException($"Invalid pageSize: {request.PageSize}. Must be between 1 and 100.", A2AErrorCode.InvalidParams);
        if (request.HistoryLength is < 0)
            throw new A2AException($"Invalid historyLength: {request.HistoryLength}. Must be non-negative.", A2AErrorCode.InvalidParams);
        var start = 0;
        if (!string.IsNullOrEmpty(request.PageToken) && (!int.TryParse(request.PageToken, out start) || start < 0))
            throw new A2AException($"Invalid pageToken: {request.PageToken}", A2AErrorCode.InvalidParams);

        if (A2ATaskOwner.Of(httpUser?.User) is not { } caller) return new ListTasksResponse();

        var own = new List<AgentTask>();
        var seen = new HashSet<string>(StringComparer.Ordinal);   // a task that changes between two pages can be on both
        string? token = null;
        while (true)
        {
            var page = await tasks.ListTasksAsync(new ListTasksRequest
            {
                Tenant               = request.Tenant,
                ContextId            = request.ContextId,
                Status               = request.Status,
                StatusTimestampAfter = request.StatusTimestampAfter,
                HistoryLength        = request.HistoryLength,
                IncludeArtifacts     = request.IncludeArtifacts,
                // The SDK's store copies every task it holds for each page it is asked: one page, then, as before. A
                // host's own store is asked no more than the SDK itself would ask it.
                PageSize             = tasks is InMemoryTaskStore ? int.MaxValue : 100,
                PageToken            = token,
            }, cancellationToken);
            own.AddRange(page.Tasks.Where(t => A2ATaskOwner.OfTask(t) == caller && seen.Add(t.Id)));
            if (string.IsNullOrEmpty(page.NextPageToken) || page.NextPageToken == token) break;
            token = page.NextPageToken;
        }

        var shown = own.Skip(start).Take(request.PageSize ?? 50).ToList();
        return new ListTasksResponse
        {
            Tasks         = shown,
            PageSize      = shown.Count,
            TotalSize     = own.Count,
            NextPageToken = start + shown.Count < own.Count && shown.Count > 0
                ? (start + shown.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : string.Empty,
        };
    }

    /// <summary>Whether <paramref name="taskId"/> names a task that is somebody else's: one with no owner is not.</summary>
    private async Task<bool> IsAnothersAsync(string? taskId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(taskId)) return false;
        if (A2ATaskOwner.OfTask(await tasks.GetTaskAsync(taskId, cancellationToken)) is not { } owner) return false;

        var user = httpUser?.User;
        if (owner == A2ATaskOwner.Of(user)) return false;
        agent.LogAnothersTask(taskId, user);
        return true;
    }

    /// <summary>The SDK's answer about a task: to a caller whose task it is not, its answer about a task that does not exist.</summary>
    private async Task<T> ForItsOwnerAsync<T>(string? taskId, Action<string> rename, Func<Task<T>> ask, CancellationToken cancellationToken)
        => await IsAnothersAsync(taskId, cancellationToken) ? await AsMissingAsync(taskId!, rename, ask) : await ask();

    /// <summary><see cref="ForItsOwnerAsync"/>, for an answer that is a stream.</summary>
    private async IAsyncEnumerable<StreamResponse> StreamForItsOwnerAsync(
        string? taskId, Action<string> rename, Func<CancellationToken, IAsyncEnumerable<StreamResponse>> open,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (await IsAnothersAsync(taskId, cancellationToken))
        {
            await AsMissingAsync(taskId!, rename, async () =>
            {
                await foreach (var _ in open(cancellationToken)) { }   // no event comes of a missing task: the SDK throws
                return true;
            });
            yield break;
        }
        await foreach (var update in open(cancellationToken)) yield return update;
    }

    /// <summary>
    /// Asks the SDK under an id that no task has, and puts the caller's id back in what it says. Refused here instead,
    /// before the SDK's own checks or in other words, the caller could tell a task that exists from one that does not:
    /// the SDK refuses a webhook in a message, or a wrong <c>historyLength</c>, before it looks for the task.
    /// </summary>
    private static async Task<T> AsMissingAsync<T>(string taskId, Action<string> rename, Func<Task<T>> ask)
    {
        var missing = Guid.NewGuid().ToString("N");
        rename(missing);
        try
        {
            return await ask();
        }
        catch (A2AException ex) when (ex.Message.Contains(missing, StringComparison.Ordinal))
        {
            throw new A2AException(ex.Message.Replace(missing, taskId, StringComparison.Ordinal), ex.ErrorCode);
        }
        finally
        {
            rename(taskId);
        }
    }

    public Task<AgentCard> GetExtendedAgentCardAsync(GetExtendedAgentCardRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => sdk.GetExtendedAgentCardAsync(request, requestContext, cancellationToken);

    /// <summary>
    /// The SDK's server cancels and joins the turns still running when it is disposed: the container disposes this
    /// instead of it, so this passes it on.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        switch (sdk)
        {
            case IAsyncDisposable async: await async.DisposeAsync(); break;
            case IDisposable sync:       sync.Dispose();             break;
        }
    }
}
