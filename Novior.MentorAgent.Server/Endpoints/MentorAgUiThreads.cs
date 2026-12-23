namespace Novior.MentorAgent.Server.Endpoints;

/// <summary>
/// Story 1326 — one DI scope per AG-UI thread of a signed-in caller, so the orchestrator, its session, its MCP
/// connections and its memory outlive a run, as <c>MentorHubScopes</c> keeps them for a SignalR connection.
///
/// <para>
/// An AG-UI client sends the whole conversation with every run, and the endpoint reads only the last user message of
/// it: the client's <c>system</c>, <c>assistant</c> and <c>tool</c> messages would otherwise rewrite what the model
/// saw. So the history lives here. A thread is keyed by the caller <b>and</b> the <c>threadId</c>: the id is the
/// client's to choose, and on its own it would let one user continue another's conversation.
/// </para>
///
/// <para>
/// A separate store from the hub's on purpose: no hub endpoint (<c>/mentor/cancel</c>, <c>/mentor/session</c>) can
/// reach a thread by naming it. An anonymous caller has nothing to be recognised by, so its run gets a scope of its own
/// that closes with its turn. A thread's scope closes after <see cref="MentorAgUiOptions.ThreadIdleTimeout"/> with no
/// run, or when its caller starts more threads than <see cref="MentorAgUiOptions.MaxThreadsPerCaller"/>; never while a
/// turn is inside it.
/// </para>
///
/// <para>
/// Slice 2 — a turn outlives the run that started it when it raises a confirmation (<see cref="MentorAgUiTurn"/>). The
/// confirmation is found here by its id, for the resume that answers it, and only for its owner: the signed-in caller
/// who started the turn, or, when that was anonymous, whoever names both the interrupt and the thread.
/// </para>
/// </summary>
internal sealed class MentorAgUiThreads : IAsyncDisposable
{
    /// <summary>How often closed threads are looked for between runs; a run also looks, before it takes a thread.</summary>
    internal static readonly TimeSpan SweepPeriod = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Dictionary<(string Caller, string Thread), Entry> _threads = [];

    // An anonymous run's scope, while a request or a turn is inside it; and every confirmation that waits for a resume.
    private readonly HashSet<Entry> _anonymous = [];
    private readonly Dictionary<Guid, Entry> _byInterrupt = [];
    private readonly Lock _lock = new();
    private ITimer? _sweeper;
    private bool _disposed;

    public MentorAgUiThreads(IServiceScopeFactory scopeFactory, IServiceProvider services, ILogger<MentorAgUiThreads> logger)
    {
        _scopeFactory = scopeFactory;
        _time = services.GetService<TimeProvider>() ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>Why a run could not take its thread, or a resume its confirmation.</summary>
    internal enum Refusal
    {
        /// <summary>It could: the request has its lease.</summary>
        None,

        /// <summary>Another request of the same thread is in progress (409).</summary>
        Busy,

        /// <summary>The caller has <see cref="MentorAgUiOptions.MaxThreadsPerCaller"/> threads, all with a turn in progress (429).</summary>
        TooMany,

        /// <summary>The application is stopping (503).</summary>
        Closed,

        /// <summary>A confirmation of the thread waits for its answer: only the resume that answers it may run (409).</summary>
        AwaitingAnswer,

        /// <summary>
        /// Story 1790, slice 2 — a front end's action of the thread waits for its result: only the run that carries it may
        /// run (409).
        /// </summary>
        AwaitingResult,

        /// <summary>No confirmation with that id waits in that thread (404).</summary>
        NotFound,

        /// <summary>The confirmation is a signed-in caller's, and the resume comes from an anonymous one (401).</summary>
        Unauthorized,

        /// <summary>The confirmation is another signed-in caller's (403).</summary>
        Forbidden,
    }

    /// <summary>How many threads of signed-in callers are open, for the tests.</summary>
    internal int Count
    {
        get { lock (_lock) return _threads.Count; }
    }

    /// <summary>The services of the first open thread named <paramref name="threadId"/>, for the tests.</summary>
    internal IServiceProvider? ServicesOf(string threadId)
    {
        lock (_lock)
            return _threads.FirstOrDefault(p => p.Key.Thread == threadId).Value?.Scope.ServiceProvider;
    }

    /// <summary>
    /// Takes the scope of <paramref name="threadId"/> for one run of <paramref name="caller"/>, creating it on the
    /// thread's first run. A <see langword="null"/> caller is anonymous: a scope of its own, closed with its turn.
    /// </summary>
    internal Refusal TryBegin(string? caller, string threadId, MentorAgUiOptions options, out Lease? lease)
    {
        lease = null;
        List<AsyncServiceScope> closing = [];
        try
        {
            lock (_lock)
            {
                if (_disposed) return Refusal.Closed;

                var now = _time.GetUtcNow();
                Entry? entry;
                if (caller is null)
                {
                    entry = new Entry(_scopeFactory.CreateAsyncScope(), options.ThreadIdleTimeout, null, threadId);
                    _anonymous.Add(entry);
                }
                else
                {
                    CollectIdle(now, closing);

                    var key = (caller, threadId);
                    if (_threads.TryGetValue(key, out entry))
                    {
                        if (entry.AwaitingAnswer is not null) return entry.AwaitingCall ? Refusal.AwaitingResult : Refusal.AwaitingAnswer;
                        if (entry.Busy || entry.Turn is not null) return Refusal.Busy;
                    }
                    else
                    {
                        var mine = _threads.Where(p => p.Key.Caller == caller).ToList();
                        if (mine.Count >= Math.Max(1, options.MaxThreadsPerCaller))
                        {
                            var oldest = mine.Where(p => p.Value.IsIdle).OrderBy(p => p.Value.LastUsed).FirstOrDefault();
                            if (oldest.Value is null) return Refusal.TooMany;
                            _threads.Remove(oldest.Key);
                            closing.Add(oldest.Value.Scope);
                        }

                        entry = new Entry(_scopeFactory.CreateAsyncScope(), options.ThreadIdleTimeout, caller, threadId);
                        _threads[key] = entry;
                        _sweeper ??= _time.CreateTimer(_ => Sweep(), null, SweepPeriod, SweepPeriod);
                    }
                }

                entry.LastUsed = now;
                lease = Hold(entry);
                return Refusal.None;
            }
        }
        finally
        {
            foreach (var scope in closing) _ = CloseAsync(scope);
        }
    }

    /// <summary>
    /// Takes the turn that waits for the answer to <paramref name="interruptId"/> in <paramref name="threadId"/>, for the
    /// resume of <paramref name="caller"/>. A refused resume leaves the confirmation waiting: its owner can still answer.
    /// With <paramref name="call"/>, the same for the run that carries the result of the front end's call
    /// <paramref name="interruptId"/> (story 1790, slice 2): a result never answers a confirmation, nor a resume a call.
    /// </summary>
    internal Refusal TryResume(string? caller, string threadId, Guid interruptId, out Lease? lease, bool call = false)
    {
        lease = null;
        lock (_lock)
        {
            if (_disposed) return Refusal.Closed;
            if (!_byInterrupt.TryGetValue(interruptId, out var entry) || entry.ThreadId != threadId || entry.Turn is null
                || entry.AwaitingCall != call)
                return Refusal.NotFound;

            // The confirmation is its owner's (BUG-058), as on /mentor/approve: a signed-in owner's is answered by the same
            // principal only. An anonymous owner has nothing to compare: the two ids are all there is.
            if (entry.Caller is not null)
            {
                if (caller is null) return Refusal.Unauthorized;
                if (caller != entry.Caller) return Refusal.Forbidden;
            }
            if (entry.Busy) return Refusal.Busy;

            // One answer per confirmation: the next resume with the same id finds nothing.
            _byInterrupt.Remove(interruptId);
            entry.AwaitingAnswer = null;
            entry.AwaitingCall = false;
            entry.LastUsed = _time.GetUtcNow();
            lease = Hold(entry);
            return Refusal.None;
        }
    }

    /// <summary>A request takes the entry. Under the lock.</summary>
    private Lease Hold(Entry entry)
    {
        var lease = new Lease(this, entry);
        entry.Busy = true;
        entry.Holder = lease;
        return lease;
    }

    /// <summary>The request of <paramref name="lease"/> is over. An anonymous scope with no turn left in it closes.</summary>
    private ValueTask EndRequest(Lease lease)
    {
        var entry = lease.Entry;
        bool close;
        lock (_lock)
        {
            // A turn that raised a confirmation let its request go already, and a resume may hold the entry by now.
            if (entry.Holder == lease)
            {
                entry.Busy = false;
                entry.Holder = null;
            }
            entry.LastUsed = _time.GetUtcNow();
            close = entry.Caller is null && entry.IsIdle && _anonymous.Remove(entry);
        }
        return close ? new ValueTask(CloseAsync(entry.Scope)) : ValueTask.CompletedTask;
    }

    /// <summary>
    /// The turn of <paramref name="entry"/> waits for the answer to <paramref name="interruptId"/>: a confirmation's, or
    /// the result of a front end's <paramref name="call"/>.
    /// </summary>
    private void Raised(Entry entry, Guid interruptId, bool call)
    {
        lock (_lock)
        {
            if (entry.AwaitingAnswer is { } before) _byInterrupt.Remove(before);
            entry.AwaitingAnswer = interruptId;
            entry.AwaitingCall = call;
            _byInterrupt[interruptId] = entry;

            // The run that carried the turn ends with the interrupt: the resume may take the entry as soon as it comes.
            entry.Busy = false;
            entry.Holder = null;
            entry.LastUsed = _time.GetUtcNow();
        }
    }

    /// <summary>The turn of <paramref name="entry"/> is over: the thread is free for a new run.</summary>
    private void Ended(Entry entry)
    {
        bool close;
        lock (_lock)
        {
            if (entry.AwaitingAnswer is { } id) _byInterrupt.Remove(id);
            entry.AwaitingAnswer = null;
            entry.AwaitingCall = false;
            entry.Turn = null;
            entry.LastUsed = _time.GetUtcNow();
            close = !_disposed && entry.Caller is null && entry.IsIdle && _anonymous.Remove(entry);
        }
        if (close) _ = CloseAsync(entry.Scope);
    }

    private void Sweep()
    {
        List<AsyncServiceScope> closing = [];
        lock (_lock)
        {
            if (_disposed) return;
            CollectIdle(_time.GetUtcNow(), closing);
        }
        foreach (var scope in closing) _ = CloseAsync(scope);
    }

    /// <summary>Takes out of the map every thread with no turn for longer than its idle timeout. Under the lock.</summary>
    private void CollectIdle(DateTimeOffset now, List<AsyncServiceScope> closing)
    {
        foreach (var (key, entry) in _threads.Where(p => p.Value.IsIdle && now - p.Value.LastUsed >= p.Value.IdleTimeout).ToList())
        {
            _threads.Remove(key);
            closing.Add(entry.Scope);
        }
    }

    /// <summary>Disposes a thread's scope: its orchestrator, its MCP connections. Outside the lock: it can take a while.</summary>
    private async Task CloseAsync(AsyncServiceScope scope)
    {
        try
        {
            await scope.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MentorAgent:AG-UI] Closing the scope of a thread failed.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Entry> entries;
        List<MentorAgUiTurn> turns;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            entries = [.. _threads.Values, .. _anonymous];
            turns = [.. entries.Select(e => e.Turn).OfType<MentorAgUiTurn>()];
            _threads.Clear();
            _anonymous.Clear();
            _byInterrupt.Clear();
        }
        _sweeper?.Dispose();

        // A turn that waits for an answer nobody will give stops as with Stop, before its scope goes.
        foreach (var turn in turns) turn.Stop();
        foreach (var turn in turns)
        {
            try
            {
                await turn.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[MentorAgent:AG-UI] A turn did not stop with the application.");
            }
        }
        foreach (var entry in entries) await CloseAsync(entry.Scope);
    }

    internal sealed class Entry(AsyncServiceScope scope, TimeSpan idleTimeout, string? caller, string threadId)
    {
        public AsyncServiceScope Scope { get; } = scope;
        public TimeSpan IdleTimeout { get; } = idleTimeout;

        /// <summary>The caller's key; <see langword="null"/> for an anonymous run.</summary>
        public string? Caller { get; } = caller;
        public string ThreadId { get; } = threadId;

        /// <summary>A request — a run, or the resume that carries the turn on — is inside the thread.</summary>
        public bool Busy { get; set; }
        public Lease? Holder { get; set; }

        /// <summary>The turn alive in the thread, from its run to its end, across the confirmations it raises.</summary>
        public MentorAgUiTurn? Turn { get; set; }

        /// <summary>The confirmation the turn waits for, while no request carries it.</summary>
        public Guid? AwaitingAnswer { get; set; }

        /// <summary>Whether <see cref="AwaitingAnswer"/> is the id of a front end's call, which a result answers.</summary>
        public bool AwaitingCall { get; set; }

        /// <summary>
        /// Story 1790 — the rules of the front end's context left out the last time the log said so
        /// (<see cref="MentorAgUiContext.Show"/>): a client sends its context at every run.
        /// </summary>
        public string? ContextLeftOut { get; set; }

        public DateTimeOffset LastUsed { get; set; }

        /// <summary>Nothing inside: the thread may close.</summary>
        public bool IsIdle => !Busy && Turn is null;
    }

    /// <summary>One request inside a thread's scope. Disposing it ends the request, not the turn.</summary>
    internal sealed class Lease : IAsyncDisposable
    {
        private readonly MentorAgUiThreads _owner;

        internal Lease(MentorAgUiThreads owner, Entry entry)
        {
            _owner = owner;
            Entry = entry;
        }

        internal Entry Entry { get; }

        /// <summary>The services of the thread's scope.</summary>
        internal IServiceProvider Services => Entry.Scope.ServiceProvider;

        /// <summary>The turn the resume carries on; <see langword="null"/> for a run, until it starts one.</summary>
        internal MentorAgUiTurn? Turn
        {
            get { lock (_owner._lock) return Entry.Turn; }
        }

        /// <summary>Starts a turn in the thread, for the run that holds this lease.</summary>
        internal MentorAgUiTurn BeginTurn(TimeSpan resumeWindow, ILogger logger)
        {
            var entry = Entry;
            var turn = new MentorAgUiTurn(Services, resumeWindow, _owner._time, logger,
                (id, call) => _owner.Raised(entry, id, call), () => _owner.Ended(entry));
            lock (_owner._lock) entry.Turn = turn;
            return turn;
        }

        public ValueTask DisposeAsync() => _owner.EndRequest(this);
    }
}
