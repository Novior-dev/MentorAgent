using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using AGUI.Abstractions;
using Microsoft.AspNetCore.Http;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Middleware;
using Novior.MentorAgent.Server.Hubs;

namespace Novior.MentorAgent.Server.Endpoints;

/// <summary>
/// Story 1326, slice 2 — one turn of an AG-UI thread, from the run that starts it to its end, across the confirmations it
/// raises.
///
/// <para>
/// A confirmation ends the run that carries it with an interrupt (<c>RUN_FINISHED</c> with an <c>interrupt</c> outcome,
/// one interrupt whose id is the confirmation's), and the turn waits for its answer in the thread, not in a request. The
/// resume that answers it is a new run, which carries the rest of the turn: its events, the next confirmation, the end.
/// </para>
///
/// <para>
/// The turn's cancellation is its own. The request that carries it cancels it when its client goes away; while the turn
/// waits for an answer no request carries it, and <see cref="MentorAgUiOptions.ResumeWindow"/> bounds the wait: past it
/// the turn stops as with Stop, and a resume finds nothing to answer.
/// </para>
///
/// <para>
/// Slice 3 — what the protocol has no event for goes as a <c>CUSTOM</c> event, with the value of the SSE frame of
/// <c>/mentor/chat</c>: who answers (<c>mentor.answering</c>), the generative cards (<c>mentor.cards</c>), a navigation
/// (<c>mentor.navigation</c>), and the machine-readable mark of AI-generated text, once per message, right after its
/// <c>TEXT_MESSAGE_START</c> (<c>mentor.aiGenerated</c>). Each goes where the core raises it, inside a message too: the
/// protocol does not close a message for a <c>CUSTOM</c>, and a client that does not read them gets the same text.
/// </para>
///
/// <para>
/// Story 1790, slice 2 — a front end's action runs in the client as a confirmation is answered there: the run that calls
/// it ends, and the turn waits in the thread for the run that carries its result (<see cref="CallAsync"/>).
/// </para>
/// </summary>
internal sealed class MentorAgUiTurn
{
    /// <summary>The <c>name</c> of the <c>CUSTOM</c> event that says who answers, before the text that comes from it.</summary>
    internal const string AnsweringEvent = "mentor.answering";

    /// <summary>The <c>name</c> of the <c>CUSTOM</c> event that carries generative cards.</summary>
    internal const string CardsEvent = "mentor.cards";

    /// <summary>The <c>name</c> of the <c>CUSTOM</c> event that asks the client to go to a page.</summary>
    internal const string NavigationEvent = "mentor.navigation";

    /// <summary>The <c>name</c> of the <c>CUSTOM</c> event that marks a message as AI-generated.</summary>
    internal const string AiGeneratedEvent = "mentor.aiGenerated";

    /// <summary>
    /// The protocol's own contract for its events, as Agent Framework writes them: the polymorphic <c>type</c>, camelCase
    /// names, optional fields with no value left out.
    /// </summary>
    private static readonly JsonSerializerOptions EventJson = new()
    {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(AGUIJsonUtilities.DefaultTypeInfoResolver, new DefaultJsonTypeInfoResolver()),
    };

    // One writer, one queue, as on /mentor/chat: the events are raised from different places of a turn, and a response
    // takes one write at a time. The queue is the turn's: a run reads it up to its last event, the next run goes on.
    private readonly Channel<BaseEvent> _events = Channel.CreateUnbounded<BaseEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _sync = new();
    private readonly IMentorStateService _state;
    private readonly MentorTurnContext _turnContext;
    private readonly MentorApprovalOwners _owners;
    private readonly TimeProvider _time;
    private readonly TimeSpan _resumeWindow;
    private readonly ILogger _logger;
    private readonly Action<Guid, bool> _raised;
    private readonly Action _ended;

    // Under _sync: the run that carries the turn now, the message in progress, the first error, the confirmation that
    // waits for its answer and the request whose client going away stops the turn.
    private (string ThreadId, string RunId) _run;
    private string? _messageId;
    private (string Message, string? Code)? _failure;
    private Guid? _pending;
    private bool _expired;

    // Story 1790, slice 2, under _sync: the front end's call that waits for its result — _pending is its id — and the
    // one a run took over, which that run answers.
    private TaskCompletionSource<bool>? _call;
    private TaskCompletionSource<bool>? _answer;
    private bool _over;
    private ITimer? _resumeTimer;
    private CancellationTokenRegistration _request;

    /// <param name="services">The thread's scope.</param>
    /// <param name="resumeWindow">How long a confirmation waits for the resume that answers it.</param>
    /// <param name="time">The clock of the resume window.</param>
    /// <param name="logger">The endpoint's logger.</param>
    /// <param name="raised">
    /// Told the id of a confirmation the turn raised, before its interrupt is sent, or of a front end's call it made
    /// (<see langword="true"/>), before its events are sent.
    /// </param>
    /// <param name="ended">Told the turn is over, after its last event.</param>
    internal MentorAgUiTurn(
        IServiceProvider services, TimeSpan resumeWindow, TimeProvider time, ILogger logger, Action<Guid, bool> raised, Action ended)
    {
        _state = services.GetRequiredService<IMentorStateService>();
        _turnContext = services.GetRequiredService<MentorTurnContext>();
        _owners = services.GetRequiredService<MentorApprovalOwners>();
        _resumeWindow = resumeWindow;
        _time = time;
        _logger = logger;
        _raised = raised;
        _ended = ended;
    }

    /// <summary>The turn, until its end. Done once the thread is told it is over.</summary>
    internal Task Completion { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Starts the turn with the run <paramref name="run"/>, carried by the request of <paramref name="requestAborted"/>:
    /// <c>RUN_STARTED</c>, then the turn on <paramref name="text"/>.
    /// </summary>
    internal void Start(IMentorOrchestrator orchestrator, string text, (string ThreadId, string RunId) run, CancellationToken requestAborted)
    {
        lock (_sync)
        {
            _run = run;
            Emit(RunStarted(run));
        }

        _state.OnStreamingChunk       += OnChunk;
        _state.OnStreamingCompleted   += OnMessageCompleted;
        _state.OnError                += OnError;
        _state.OnConfirmationRequired += OnConfirmation;
        _state.OnAgentAnswering       += OnAnswering;
        _state.OnCardsReady           += OnCards;
        _state.OnNavigationRequested  += OnNavigation;

        Attach(requestAborted);
        Completion = RunAsync(orchestrator, text);
    }

    /// <summary>
    /// Takes the turn for the resume <paramref name="run"/>, which answers <paramref name="actionId"/>: <c>RUN_STARTED</c>
    /// of the new run, before the answer lets the turn go on. <see langword="false"/> when that confirmation no longer
    /// waits — answered, past its resume window, or its turn stopped. With <paramref name="call"/>, the same for the run
    /// that carries the result of the front end's call <paramref name="actionId"/>, which <see cref="Answer"/> then gives.
    /// </summary>
    internal bool TryTakeOver(Guid actionId, (string ThreadId, string RunId) run, bool call = false)
    {
        lock (_sync)
        {
            if (_over || _expired || _cts.IsCancellationRequested || _pending != actionId || (_call is not null) != call)
                return false;

            _resumeTimer?.Dispose();
            _resumeTimer = null;
            _pending = null;
            _answer = _call;
            _call = null;
            _run = run;

            // What the turn wrote with no run to carry it — after the gate's own timeout answered for nobody — belongs to
            // no run: the new one starts clean.
            while (_events.Reader.TryRead(out _)) { }
            Emit(RunStarted(run));
            return true;
        }
    }

    /// <summary>
    /// Story 1790, slice 2 — the result of the front end's call that a run took over (<see cref="TryTakeOver"/>): the
    /// action ran in the client, or failed there.
    /// </summary>
    internal void Answer(bool ran)
    {
        TaskCompletionSource<bool>? answer;
        lock (_sync)
        {
            answer = _answer;
            _answer = null;
        }
        answer?.TrySetResult(ran);
    }

    /// <summary>
    /// Story 1790, slice 2 — runs the front end's action <paramref name="tool"/> in the client. The run gets
    /// <c>TOOL_CALL_START</c>, <c>TOOL_CALL_ARGS</c> and <c>TOOL_CALL_END</c>, with an id of the server's, random, and ends
    /// (<c>RUN_FINISHED</c>); the turn waits in its thread, as for a confirmation, for the run that carries the tool's
    /// message with that id. The action ran when that message has no <c>error</c>, and failed when it has one
    /// (<see cref="MentorUIActionClientException"/>): its content is never read. Past the resume window the action failed
    /// (<see cref="TimeoutException"/>) and the turn goes on; Stop ends the wait (<see cref="OperationCanceledException"/>).
    /// </summary>
    internal async Task CallAsync(MentorAgUiFrontEnd.Tool tool, object? parameter)
    {
        // Before any event: arguments the front end cannot read fail the action here, and the model reads why.
        var arguments = MentorAgUiFrontEnd.ArgumentsOf(tool, parameter);
        var id = Guid.NewGuid();
        var call = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            _cts.Token.ThrowIfCancellationRequested();
            if (_over) throw new InvalidOperationException("The turn is over.");

            EndMessage();
            _pending = id;
            _expired = false;
            _call = call;

            // Before the events leave: from then on the client knows the id, and the thread finds it for the result.
            _raised(id, true);

            // No request carries the turn while it waits: the run's client closes, the turn goes on waiting.
            _request.Unregister();
            _request = default;
            _resumeTimer?.Dispose();
            _resumeTimer = _time.CreateTimer(s => Expire((Guid)s!), id, _resumeWindow, Timeout.InfiniteTimeSpan);

            var callId = id.ToString();
            Emit(new ToolCallStartEvent { ToolCallId = callId, ToolCallName = tool.Name });
            Emit(new ToolCallArgsEvent { ToolCallId = callId, Delta = arguments });
            Emit(new ToolCallEndEvent { ToolCallId = callId });

            // A run that stops on a front end's call completed: the protocol names the call left for the client.
            Emit(new RunFinishedEvent
            {
                ThreadId = _run.ThreadId,
                RunId = _run.RunId,
                Outcome = new RunFinishedSuccessOutcome { PendingToolCallIds = [callId] },
            });
        }

        _logger.LogInformation(
            "[MentorAgent:AG-UI] run.tool-call: the front end's action '{Tool}' runs in the client; the run ends and the turn waits for its result.",
            tool.Name);

        if (!await call.Task.WaitAsync(_cts.Token).ConfigureAwait(false))
            throw new MentorUIActionClientException(MentorAgUiFrontEnd.ClientError);
    }

    /// <summary>The request of <paramref name="requestAborted"/> carries the turn: its client going away stops it.</summary>
    internal void Attach(CancellationToken requestAborted)
    {
        // Registered outside the lock: with the request already gone the callback runs here, and stops the turn at once.
        var registration = requestAborted.UnsafeRegister(static s => ((MentorAgUiTurn)s!).Stop(), this);
        lock (_sync)
        {
            if (_over)
            {
                registration.Unregister();
                return;
            }
            _request.Unregister();
            _request = registration;
        }
    }

    /// <summary>No request carries the turn any more.</summary>
    internal void Detach()
    {
        lock (_sync)
        {
            // Unregister, not Dispose: Dispose waits for a callback in progress, and that callback may wait for this lock.
            _request.Unregister();
            _request = default;
        }
    }

    /// <summary>Stops the turn, as Stop does: the client went away, nobody answered, or the application is stopping.</summary>
    internal void Stop()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException) { /* over already */ }
    }

    /// <summary>
    /// Writes the turn's events to <paramref name="ctx"/>'s response up to the last event of the run it carries: the
    /// turn's end, or the interrupt of its next confirmation.
    /// </summary>
    internal async Task PumpAsync(HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        var reader = _events.Reader;
        try
        {
            while (await reader.WaitToReadAsync(ct))
                while (reader.TryRead(out var e))
                {
                    await ctx.Response.WriteAsync("data: " + JsonSerializer.Serialize(e, typeof(BaseEvent), EventJson) + "\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                    if (e is RunFinishedEvent or RunErrorEvent) return;
                }
        }
        catch (OperationCanceledException) { /* the client went away mid-run: its request's registration stops the turn */ }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MentorAgent:AG-UI] Writing to the response failed; the remaining events of this run were not delivered.");
            Stop();
        }
    }

    private async Task RunAsync(IMentorOrchestrator orchestrator, string text)
    {
        try
        {
            await orchestrator.SendMessageAsync(new MentorUserMessage(text, null), _cts.Token);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Stopped: the client of the run went away, nobody answered within the resume window, or the application stops.
        }
        catch (Exception ex)
        {
            // Never the exception's text: it can carry a connection string, a path, a user's data.
            _logger.LogError(ex, "[MentorAgent:AG-UI] The turn of a run failed.");
            lock (_sync) _failure ??= ("The turn failed.", null);
        }
        finally
        {
            End();
        }
    }

    private void End()
    {
        BaseEvent last;
        Guid? pending;
        lock (_sync)
        {
            EndMessage();

            // An error ends the run: RUN_ERROR is the last event the protocol allows, so it is sent at the end, in place of
            // RUN_FINISHED. With no run to carry them — the turn stopped while it waited — they reach nobody.
            last = _failure is { } f
                ? new RunErrorEvent { Message = f.Message, Code = f.Code }
                : new RunFinishedEvent { ThreadId = _run.ThreadId, RunId = _run.RunId, Outcome = new RunFinishedSuccessOutcome() };

            _over = true;
            pending = _call is null ? _pending : null;   // a confirmation's: /mentor/approve knows it
            _pending = null;
            _call = null;
            _resumeTimer?.Dispose();
            _resumeTimer = null;
            _request.Unregister();
            _request = default;
        }

        _state.OnStreamingChunk       -= OnChunk;
        _state.OnStreamingCompleted   -= OnMessageCompleted;
        _state.OnError                -= OnError;
        _state.OnConfirmationRequired -= OnConfirmation;
        _state.OnAgentAnswering       -= OnAnswering;
        _state.OnCardsReady           -= OnCards;
        _state.OnNavigationRequested  -= OnNavigation;

        // The turn waits for nothing now: /mentor/approve may look at the id again, and finds no wait (404).
        if (pending is { } id) _owners.ForgetAgUi(id);

        // The thread is free before the run's last event leaves: the client that reads it may start the next run at once.
        _ended();
        lock (_sync)
        {
            Emit(last);
            _events.Writer.TryComplete();
        }
    }

    private void OnChunk(string chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return;   // the protocol wants a delta with text in it
        lock (_sync)
        {
            if (_messageId is null)
            {
                _messageId = Guid.NewGuid().ToString("N");
                Emit(new TextMessageStartEvent { MessageId = _messageId, Role = "assistant" });

                // The mark of AI-generated text, once per message, where the SSE stream puts aiGenerated on each chunk.
                Emit(CustomEventOf(AiGeneratedEvent, new { messageId = _messageId }));
            }
            Emit(new TextMessageContentEvent { MessageId = _messageId, Delta = chunk });
        }
    }

    // Story 1942 — who answers, before the text that comes from it: the words of the SSE frame answering for the kind,
    // "team" only for a team member (FrameJson leaves out a null).
    private void OnAnswering(MentorAnswerer answerer)
        => Custom(AnsweringEvent, new { kind = MentorAnswererWire.Kind(answerer.Kind), name = answerer.Name, team = answerer.Team });

    // #14 L2 — generative cards, written as the SSE frame cards writes them: camelCase, enums as words.
    private void OnCards(IReadOnlyList<MentorCard> cards) => Custom(CardsEvent, new { cards });

    // navigate_to is a core tool: without this event the model announces the move and the client stays where it was.
    private void OnNavigation(string url) => Custom(NavigationEvent, new { url });

    private void Custom(string name, object value)
    {
        var e = CustomEventOf(name, value);
        lock (_sync) Emit(e);
    }

    private static CustomEvent CustomEventOf(string name, object value)
        => new() { Name = name, Value = JsonSerializer.SerializeToElement(value, MentorSseEndpoint.FrameJson) };

    // BUG-266 — the end of a message, which is not the end of the turn: each message of a turn is its own
    // TEXT_MESSAGE_START … END.
    private void OnMessageCompleted()
    {
        lock (_sync) EndMessage();
    }

    // A turn refused before the model says why, as a code (story 1850: "assistant.off").
    private void OnError(string error)
    {
        lock (_sync) _failure ??= (error, _turnContext.RefusalCode);
    }

    /// <summary>
    /// The gate asks for a confirmation: the run ends with an interrupt, and the turn waits for the resume that answers it.
    /// The waiter exists already — NotifyConfirmationRequired registers it before raising this event — so an answer that
    /// comes at once is kept.
    /// </summary>
    private void OnConfirmation(ConfirmationRequest request)
    {
        lock (_sync)
        {
            if (_over) return;
            EndMessage();
            _pending = request.ActionId;
            _expired = false;

            // Before the interrupt leaves: from then on the client knows the id. /mentor/approve does not answer it (P6c),
            // and the thread finds it for the resume.
            _owners.MarkAgUi(request.ActionId);
            _raised(request.ActionId, false);

            // No request carries the turn while it waits: the run's client may close, the turn goes on waiting.
            _request.Unregister();
            _request = default;

            var expires = _time.GetUtcNow() + _resumeWindow;
            _resumeTimer?.Dispose();
            _resumeTimer = _time.CreateTimer(s => Expire((Guid)s!), request.ActionId, _resumeWindow, Timeout.InfiniteTimeSpan);

            // No toolCallId: with one, an AG-UI client shows it as an approval of a tool call of its own (and answers with
            // that call); without, as an interrupt to answer, which is what it is.
            Emit(new RunFinishedEvent
            {
                ThreadId = _run.ThreadId,
                RunId = _run.RunId,
                Outcome = new RunFinishedInterruptOutcome
                {
                    Interrupts =
                    [
                        new AGUIInterrupt
                        {
                            Id = request.ActionId.ToString(),
                            Reason = InterruptReasons.Confirmation,
                            Message = request.Message,
                            ExpiresAt = expires.ToString("O", CultureInfo.InvariantCulture),
                        },
                    ],
                },
            });
        }

        _logger.LogInformation(
            "[MentorAgent:AG-UI] run.interrupted: '{Tool}' waits for its confirmation; the run ends with an interrupt.", request.ToolName);
    }

    private void Expire(Guid actionId)
    {
        TaskCompletionSource<bool>? call;
        lock (_sync)
        {
            if (_over || _pending != actionId) return;
            _expired = true;   // a resume from now on finds nothing to answer
            call = _call;
            _call = null;
            if (call is not null) _pending = null;
        }

        // Story 1790, slice 2 — a front end's call: the action failed, and the turn goes on without it.
        if (call is not null)
        {
            _logger.LogInformation(
                "[MentorAgent:AG-UI] run.tool-call-expired: no result of the front end's action within the resume window ({Window}); the action failed and the turn goes on.",
                _resumeWindow);
            call.TrySetException(new TimeoutException($"The page did not answer the action within {_resumeWindow}."));
            return;
        }

        _logger.LogInformation(
            "[MentorAgent:AG-UI] run.resume-expired: no answer within the resume window ({Window}); the turn stops and the action does not run.",
            _resumeWindow);
        Stop();
    }

    private static RunStartedEvent RunStarted((string ThreadId, string RunId) run)
        => new() { ThreadId = run.ThreadId, RunId = run.RunId, ProtocolVersion = AGUIProtocol.Version };

    /// <summary>Ends the message in progress. Under <see cref="_sync"/>.</summary>
    private void EndMessage()
    {
        if (_messageId is null) return;
        Emit(new TextMessageEndEvent { MessageId = _messageId });
        _messageId = null;
    }

    private void Emit(BaseEvent e)
    {
        if (!_events.Writer.TryWrite(e))
            _logger.LogWarning("[MentorAgent:AG-UI] Event '{Type}' could not be queued.", e.GetType().Name);
    }
}
