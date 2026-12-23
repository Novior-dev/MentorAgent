using Microsoft.AspNetCore.Http;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Server.Auth;
using Novior.MentorAgent.Server.Extensions;
using Novior.MentorAgent.Server.Hubs;

namespace Novior.MentorAgent.Server.Endpoints;

/// <summary>
/// Story 1326 — the AG-UI endpoint: a chat component that speaks the AG-UI protocol (1.0) talks to MentorAgent with the
/// gate, the policies and the per-user limits of the other channels. Mapped only by <c>MapMentorAgentAgUi</c>.
///
/// <code>
/// POST /mentor/ag-ui   (RunAgentInput, application/json)
/// data: {"type":"RUN_STARTED","threadId":"…","runId":"…"}
/// data: {"type":"CUSTOM","name":"mentor.answering","value":{"kind":"coordinator","name":"…"}}
/// data: {"type":"TEXT_MESSAGE_START","messageId":"…","role":"assistant"}
/// data: {"type":"CUSTOM","name":"mentor.aiGenerated","value":{"messageId":"…"}}
/// data: {"type":"TEXT_MESSAGE_CONTENT","messageId":"…","delta":"Hello"}
/// data: {"type":"TEXT_MESSAGE_END","messageId":"…"}
/// data: {"type":"RUN_FINISHED","threadId":"…","runId":"…","outcome":{"type":"success"}}
/// data: {"type":"RUN_FINISHED",…,"outcome":{"type":"interrupt","interrupts":[{"id":"…","reason":"confirmation",…}]}}
/// data: {"type":"TOOL_CALL_START","toolCallId":"…","toolCallName":"…"}   (a front end's action, story 1790)
/// data: {"type":"RUN_ERROR","message":"…","code":"assistant.off"}     (instead of RUN_FINISHED)
/// </code>
///
/// <para>
/// <b>What is read of a run, and what is not.</b> The last message, which must be the user's, and its text. Nothing else
/// the client sends reaches the model: its <c>system</c> and <c>developer</c> messages would become instructions, its
/// <c>assistant</c> and <c>tool</c> messages a history the server never wrote. The conversation is the thread's, on the
/// server (<see cref="MentorAgUiThreads"/>). <c>tools</c>, <c>context</c>, <c>state</c> and <c>forwardedProps</c> are
/// not read — but for <c>tools</c> and <c>forwardedProps.pageName</c> when the application turns
/// <see cref="MentorAgUiOptions.FrontEndActions"/> on: then the tools a front end declares are the UI actions of a page,
/// within limits, which the policies offer or not (story 1790, <see cref="MentorAgUiFrontEnd"/>); and for <c>context</c>
/// when it turns <see cref="MentorAgUiOptions.FrontEndContext"/> on: then the data a front end declares reaches the model
/// as content in the user's last message, within limits, for that run only (<see cref="MentorAgUiContext"/>).
/// </para>
///
/// <para>
/// <b>A front end's action runs in the client, and its result is a new run</b> (story 1790, slice 2). When the gate lets
/// one through, the run gets its <c>TOOL_CALL_START</c>, <c>TOOL_CALL_ARGS</c> and <c>TOOL_CALL_END</c>, with an id of
/// the server's, and ends; the turn waits in its thread. The run that carries the result is one whose last message is
/// the tool's, <c>{"role":"tool","toolCallId":"…","content":"…"}</c>, with an <c>error</c> when the action failed: only
/// that id and whether there is an error are read, never the content. A result is answered as a resume is, by the caller
/// the call was made for, within <see cref="MentorAgUiOptions.ResumeWindow"/>; one that answers no call is refused with
/// 404, and a tool's message never makes anything run.
/// </para>
///
/// <para>
/// <b>A confirmation is an interrupt, and a resume only answers it.</b> When the gate asks for a confirmation the run
/// ends with an interrupt whose id is the confirmation's, and the turn waits in its thread. The resume that answers it —
/// <c>{"interruptId":"…","status":"resolved","payload":{"approved":true}}</c>, or <c>"status":"cancelled"</c> for a no —
/// is a new run that carries the rest of the turn. Nothing else of a resume is read: with the SDK's own adapter, a
/// resume that carried a tool call ran it, with the client's arguments, although no confirmation had been asked (the 1320
/// probe, P5a). Here the action that runs is the one the server's turn called, with the model's arguments, and only
/// after the answer of the caller it was raised for; a resume that answers nothing is refused with 404.
/// </para>
///
/// <para>
/// <b>What the protocol has no event for is a <c>CUSTOM</c> event</b>, with the value of the matching frame of
/// <c>/mentor/chat</c>: <c>mentor.answering</c> (<c>kind</c>, <c>name</c>, <c>team</c> for a team member),
/// <c>mentor.cards</c> (<c>cards</c>), <c>mentor.navigation</c> (<c>url</c>), and <c>mentor.aiGenerated</c>
/// (<c>messageId</c>) right after each <c>TEXT_MESSAGE_START</c>. A client that does not read them gets the same text.
/// </para>
/// </summary>
public static class MentorAgUiEndpoint
{
    /// <summary>The longest <c>threadId</c> or <c>runId</c> accepted.</summary>
    internal const int MaxIdLength = 128;

    /// <summary>One AG-UI run: <c>POST</c> with a <c>RunAgentInput</c>, answered with the run's events.</summary>
    public static async Task HandleAsync(HttpContext ctx)
    {
        // BUG-230, first: before the body is read, the turn, the memory and the per-user limit.
        if (await MentorSseEndpoint.RefuseCrossSiteRequestAsync(ctx, "AG-UI")) return;

        var logger = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MentorAgUiEndpoint).FullName!);
        var options = ctx.GetEndpoint()?.Metadata.GetMetadata<MentorAgUiOptions>() ?? new MentorAgUiOptions();

        // JSON only: a form or a text/plain body is what a page of another site can send without asking.
        if (!ctx.Request.HasJsonContentType())
        {
            await RefuseAsync(ctx, StatusCodes.Status415UnsupportedMediaType, "The body must be a RunAgentInput, as application/json.");
            return;
        }

        RunRequest run;
        try
        {
            run = await ReadAsync(ctx, options);
        }
        catch (JsonException)
        {
            await RefuseAsync(ctx, StatusCodes.Status400BadRequest, "The body is not valid JSON.");
            return;
        }

        if (run.Problem is { } problem)
        {
            await RefuseAsync(ctx, StatusCodes.Status400BadRequest, problem);
            return;
        }

        // The thread is the caller's: an id the client chose is never enough on its own. NameIdentifier, then sub, oid and
        // the name (BUG-130); a principal with none of them has nothing to be recognised by, like an anonymous one.
        var caller = ctx.User?.Identity?.IsAuthenticated == true ? PrincipalKey.Of(ctx.User) : null;
        var threads = ctx.RequestServices.GetRequiredService<MentorAgUiThreads>();

        if (run.Resume is not null || run.Result is not null)
        {
            await ResumeAsync(ctx, threads, caller, run, logger);
            return;
        }

        switch (threads.TryBegin(caller, run.ThreadId, options, out var lease))
        {
            case MentorAgUiThreads.Refusal.Busy:
                await RefuseAsync(ctx, StatusCodes.Status409Conflict, "A run of this thread is in progress.");
                return;
            case MentorAgUiThreads.Refusal.AwaitingAnswer:
                await RefuseAsync(ctx, StatusCodes.Status409Conflict,
                    "A confirmation of this thread waits for its answer: resume the run that raised it.");
                return;
            case MentorAgUiThreads.Refusal.AwaitingResult:
                await RefuseAsync(ctx, StatusCodes.Status409Conflict,
                    "A front end's action of this thread waits for its result: send the run with the tool's message.");
                return;
            case MentorAgUiThreads.Refusal.TooMany:
                await RefuseAsync(ctx, StatusCodes.Status429TooManyRequests, "Every thread of this caller has a run in progress.");
                return;
            case MentorAgUiThreads.Refusal.Closed:
                await RefuseAsync(ctx, StatusCodes.Status503ServiceUnavailable, "The application is stopping.");
                return;
        }

        await using (lease!)
            await StartAsync(ctx, lease!, run, options, logger);
    }

    /// <summary>A new run: the turn on the user's message, carried by this request up to its end or its first interrupt.</summary>
    private static async Task StartAsync(HttpContext ctx, MentorAgUiThreads.Lease lease, RunRequest run, MentorAgUiOptions options, ILogger logger)
    {
        WriteStreamHeaders(ctx);

        // Who is calling and from where, for the thread's scope, before the host's provider is asked (BUG-131, story 180).
        var services = lease.Services;
        services.GetRequiredService<MentorTransportUser>().User = ctx.User;
        services.GetRequiredService<MentorTurnContext>().Surface = MentorActionSurface.AgUi;

        var turn = lease.BeginTurn(options.ResumeWindow, logger);

        // Story 1790 — the front end's tools are the page's actions for this run, in place of the run before's, and run
        // in the client through this turn.
        if (run.Page is { } page)
            MentorAgUiFrontEnd.Show(services, page, turn, logger);

        // Story 1790, slice 3 — the data the front end declares for this run, in place of the run before's.
        if (options.FrontEndContext)
            MentorAgUiContext.Show(services, run.Context, lease.Entry, logger);

        turn.Start(services.GetRequiredService<IMentorOrchestrator>(), run.Text, (run.ThreadId, run.RunId), ctx.RequestAborted);
        await turn.PumpAsync(ctx);
    }

    /// <summary>
    /// A resume: the answer to a confirmation of this thread, from the caller it was raised for, and a new run that carries
    /// the turn on. Refused before anything is answered when no such confirmation waits. Story 1790, slice 2 — the same for
    /// the result of a front end's action (<see cref="RunRequest.Result"/>), which answers only a call of the turn.
    /// </summary>
    private static async Task ResumeAsync(HttpContext ctx, MentorAgUiThreads threads, string? caller, RunRequest run, ILogger logger)
    {
        var result = run.Result;
        var call = result is not null;
        if ((call ? result!.CallId : run.Resume!.InterruptId) is not { } actionId)
        {
            await ResumeNotFoundAsync(ctx, logger, call);
            return;
        }

        switch (threads.TryResume(caller, run.ThreadId, actionId, out var lease, call))
        {
            case MentorAgUiThreads.Refusal.NotFound:
                await ResumeNotFoundAsync(ctx, logger, call);
                return;
            case MentorAgUiThreads.Refusal.Unauthorized:
                await RefuseAsync(ctx, StatusCodes.Status401Unauthorized,
                    call ? "Sign in to send the result of this action." : "Sign in to answer this confirmation.");
                return;
            case MentorAgUiThreads.Refusal.Forbidden:
                await RefuseAsync(ctx, StatusCodes.Status403Forbidden,
                    call ? "This action was called for another user." : "This confirmation was raised for another user.");
                return;
            case MentorAgUiThreads.Refusal.Busy:
                await RefuseAsync(ctx, StatusCodes.Status409Conflict, "A run of this thread is in progress.");
                return;
            case MentorAgUiThreads.Refusal.Closed:
                await RefuseAsync(ctx, StatusCodes.Status503ServiceUnavailable, "The application is stopping.");
                return;
        }

        await using (lease!)
        {
            // RUN_STARTED of the new run goes first, before the answer lets the turn's next events out.
            var turn = lease!.Turn;
            if (turn is null || !turn.TryTakeOver(actionId, (run.ThreadId, run.RunId), call))
            {
                await ResumeNotFoundAsync(ctx, logger, call);
                return;
            }
            turn.Attach(ctx.RequestAborted);

            // Story 1790, slice 2: whether the action ran, and nothing of what the client wrote about it.
            if (result is not null)
            {
                turn.Answer(ran: !result.Failed);
                logger.LogInformation("[MentorAgent:AG-UI] run.tool-result: the front end's action {Outcome}; its content is not read.",
                    result.Failed ? "failed" : "ran");
                WriteStreamHeaders(ctx);
                await turn.PumpAsync(ctx);
                return;
            }

            // As /mentor/approve answers, with who answered going with the answer (story 180).
            var services = lease.Services;
            var resume = run.Resume!;
            var answered = await ServerEndpointExtensions.AnswerAsync(
                services.GetRequiredService<IMentorStateService>(), services.GetRequiredService<MentorApprovalStore>(),
                actionId, resume.Approved, ctx.User);
            services.GetRequiredService<MentorApprovalOwners>().ForgetAgUi(actionId);

            // Nothing waited any more: the gate's own timeout answered first. The turn goes on by itself.
            if (!answered)
            {
                turn.Detach();
                await ResumeNotFoundAsync(ctx, logger, call: false);
                return;
            }

            logger.LogInformation("[MentorAgent:AG-UI] run.resumed: the confirmation was {Answer}.", resume.Approved ? "approved" : "rejected");
            WriteStreamHeaders(ctx);
            await turn.PumpAsync(ctx);
        }
    }

    private static Task ResumeNotFoundAsync(HttpContext ctx, ILogger logger, bool call)
    {
        if (call)
        {
            logger.LogWarning("[MentorAgent:AG-UI] run.tool-result-refused: a tool's message, and no front end's action of this thread waits for its result — nothing runs.");
            return RefuseAsync(ctx, StatusCodes.Status404NotFound, "No action of this thread waits for a result.");
        }

        logger.LogWarning("[MentorAgent:AG-UI] run.resume-refused: a resume, and no confirmation of this thread waits for its answer — nothing runs.");
        return RefuseAsync(ctx, StatusCodes.Status404NotFound, "No confirmation of this thread waits for an answer.");
    }

    private static void WriteStreamHeaders(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers["Cache-Control"] = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
    }

    private static async Task RefuseAsync(HttpContext ctx, int status, string reason)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync(reason, ctx.RequestAborted);
    }

    /// <summary>What a resume answers: the confirmation, when its id is one, and the answer.</summary>
    private sealed record ResumeAnswer(Guid? InterruptId, bool Approved);

    /// <summary>
    /// Story 1790, slice 2 — the result of a front end's action: the call, when its id is one, and whether the tool's message
    /// has an <c>error</c>. Its content is not here: it is never read.
    /// </summary>
    private sealed record ToolResult(Guid? CallId, bool Failed);

    /// <summary>
    /// What the endpoint reads of a <c>RunAgentInput</c>, or why it cannot run it. <paramref name="Page"/> only with
    /// <see cref="MentorAgUiOptions.FrontEndActions"/>, and not in a resume, which carries on the turn of the run before;
    /// <paramref name="Result"/> only with it too, when the last message is a tool's. <paramref name="Context"/> only with
    /// <see cref="MentorAgUiOptions.FrontEndContext"/>, and not in a resume or a result either.
    /// </summary>
    private sealed record RunRequest(
        string ThreadId, string RunId, string Text, ResumeAnswer? Resume, string? Problem, MentorAgUiFrontEnd.Page? Page = null,
        ToolResult? Result = null, MentorAgUiContext.Declared? Context = null)
    {
        internal static RunRequest Refused(string problem) => new("", "", "", null, problem);
    }

    /// <summary>
    /// Reads the body as JSON, field by field, rather than as a <c>RunAgentInput</c>: what is not read here cannot reach
    /// a turn by a path nobody looked at.
    /// </summary>
    private static async Task<RunRequest> ReadAsync(HttpContext ctx, MentorAgUiOptions options)
    {
        using var body = await JsonDocument.ParseAsync(ctx.Request.Body, default, ctx.RequestAborted);
        var root = body.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return RunRequest.Refused("The body must be a RunAgentInput object.");

        var threadId = Id(root, "threadId");
        var runId = Id(root, "runId");
        if (threadId is null || runId is null)
            return RunRequest.Refused($"'threadId' and 'runId' are required, of 1 to {MaxIdLength} characters.");

        if (root.TryGetProperty("resume", out var resume) && resume.ValueKind != JsonValueKind.Null)
        {
            if (resume.ValueKind != JsonValueKind.Array)
                return RunRequest.Refused("'resume' must be an array.");
            if (resume.GetArrayLength() > 0)
                return ReadResume(threadId, runId, resume);
        }

        const string lastIsUser = "'messages' must end with a message of the user.";
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() == 0)
            return RunRequest.Refused(lastIsUser);

        var last = messages[messages.GetArrayLength() - 1];

        // Story 1790, slice 2 — the result of a front end's action, only when the application runs them.
        if (options.FrontEndActions && last.ValueKind == JsonValueKind.Object
            && last.TryGetProperty("role", out var lastRole) && lastRole.ValueKind == JsonValueKind.String && lastRole.GetString() == "tool")
            return ReadResult(threadId, runId, last);

        if (last.ValueKind != JsonValueKind.Object
            || !last.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String || role.GetString() != "user")
            return RunRequest.Refused(lastIsUser);

        var text = TextOf(last);
        if (string.IsNullOrWhiteSpace(text))
            return RunRequest.Refused("The last message of the user has no text: this version reads text only.");

        // Story 1790 — each off, as up to 1.8.0: neither the tools nor forwardedProps are read, nor the context.
        MentorAgUiFrontEnd.Page? page = null;
        if (options.FrontEndActions)
        {
            page = MentorAgUiFrontEnd.Read(root, options, out var problem);
            if (problem is not null) return RunRequest.Refused(problem);
        }

        MentorAgUiContext.Declared? context = null;
        if (options.FrontEndContext)
        {
            context = MentorAgUiContext.Read(root, out var problem);
            if (problem is not null) return RunRequest.Refused(problem);
        }

        return new RunRequest(threadId, runId, text, null, null, page, Context: context);
    }

    /// <summary>
    /// A resume answers one confirmation: its <c>interruptId</c>, a <c>status</c> and, when <c>resolved</c>,
    /// <c>payload.approved</c>. Any other key of the entry is refused rather than ignored, so a client that sends more
    /// learns that it is not read; inside the payload, nothing but <c>approved</c> is read — a <c>toolCall</c> there is
    /// the SDK client's own, and never decides what runs.
    /// </summary>
    /// <summary>
    /// Story 1790, slice 2 — a tool's message as the result of a front end's action: its <c>toolCallId</c>, and whether it
    /// has an <c>error</c> (a string with text). Its content, and the text of the error, are the client's and never read.
    /// </summary>
    private static RunRequest ReadResult(string threadId, string runId, JsonElement message)
    {
        if (!message.TryGetProperty("toolCallId", out var id) || id.ValueKind != JsonValueKind.String)
            return RunRequest.Refused("A tool's message needs the 'toolCallId' of the action it is the result of.");

        var failed = message.TryGetProperty("error", out var error)
                     && error.ValueKind != JsonValueKind.Null
                     && !(error.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(error.GetString()));

        // An id that is not one of ours answers nothing: 404 later, like an id that is.
        Guid? callId = Guid.TryParse(id.GetString(), out var parsed) ? parsed : null;
        return new RunRequest(threadId, runId, "", null, null, Result: new ToolResult(callId, failed));
    }

    private static RunRequest ReadResume(string threadId, string runId, JsonElement resume)
    {
        const string shape = "'resume' answers one confirmation: [{\"interruptId\":\"…\",\"status\":\"resolved\",\"payload\":{\"approved\":true}}]," +
                             " or \"status\":\"cancelled\" for a no.";
        if (resume.GetArrayLength() != 1 || resume[0].ValueKind != JsonValueKind.Object)
            return RunRequest.Refused(shape);

        var entry = resume[0];
        foreach (var property in entry.EnumerateObject())
            if (property.Name is not ("interruptId" or "status" or "payload" or "metadata"))
                return RunRequest.Refused(shape);

        if (!entry.TryGetProperty("interruptId", out var id) || id.ValueKind != JsonValueKind.String)
            return RunRequest.Refused(shape);

        bool approved;
        switch (entry.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String ? status.GetString() : null)
        {
            case "cancelled":
                approved = false;
                break;
            case "resolved"
                when entry.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object
                     && payload.TryGetProperty("approved", out var answer) && answer.ValueKind is JsonValueKind.True or JsonValueKind.False:
                approved = answer.GetBoolean();
                break;
            default:
                return RunRequest.Refused(shape);
        }

        // An id that is not one of ours answers nothing: 404 later, like an id that is.
        Guid? interruptId = Guid.TryParse(id.GetString(), out var parsed) ? parsed : null;
        return new RunRequest(threadId, runId, "", new ResumeAnswer(interruptId, approved), null);
    }

    private static string? Id(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
           && value.GetString() is { Length: > 0 and <= MaxIdLength } id
            ? id
            : null;

    /// <summary>The text of a user message: its <c>content</c> as a string, or its text parts, one per line.</summary>
    private static string TextOf(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return "";
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind != JsonValueKind.Array) return "";

        var parts = new List<string>();
        foreach (var part in content.EnumerateArray())
            if (part.ValueKind == JsonValueKind.Object
                && part.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "text"
                && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                parts.Add(text.GetString()!);
        return string.Join('\n', parts);
    }
}
