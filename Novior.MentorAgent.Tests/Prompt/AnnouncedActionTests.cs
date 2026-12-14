using FluentAssertions;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Middleware;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Tests.App;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Novior.MentorAgent.Tests.Prompt;

/// <summary>
/// Story 526 (BUG-220) — in Blocking mode with Chat Completions the model can announce an action ("Procedo a registrare la
/// nota…") and end its reply without calling it; a rule in the prompt only turned the miss into an invented "done". With
/// <see cref="MentorOptions.CheckAnnouncedActions"/>, after a turn in which nothing ran, a classifier model reads the reply;
/// when it announces an action or reports one as done, the coordinator gets one more request in the same turn, with the
/// same tools, told to call the tool now or to say that it was not done. Never a required call, never a second check.
/// </summary>
public sealed class AnnouncedActionTests
{
    private static readonly string Instruction =
        AnnouncedActionChatClient.Heading + MentorPromptTexts.English.AnnouncedActionNotRun;

    private static MentorHostFixture Host(FakeChatClient? classifier, Action<MentorOptions>? configure = null)
        => MentorHostFixture.Create(o =>
        {
            o.MemoryAutoCapture = false;
            o.CheckAnnouncedActions = true;
            if (classifier is not null) o.ClassifierChatClient = classifier;
            configure?.Invoke(o);
        }, withRecorder: true);

    private static FakeChatClient Classifier(params string[] answers)
    {
        var classifier = new FakeChatClient();
        foreach (var answer in answers) classifier.Say(answer);
        return classifier;
    }

    /// <summary>The coordinator's requests: the ones that carried tools.</summary>
    private static List<FakeChatClient.RecordedCall> Coordinator(MentorHostFixture host)
        => [.. host.Chat!.Calls.Where(c => c.Tools.Count > 0)];

    /// <summary>Whether a request carries the check's instruction, in its messages or in its instructions.</summary>
    private static bool HasInstruction(FakeChatClient.RecordedCall call)
        => (call.Instructions ?? "").Contains(AnnouncedActionChatClient.Heading)
           || call.Messages.Any(m => (m.Text ?? "").Contains(AnnouncedActionChatClient.Heading));

    /// <summary>The second request's last message when it is a user message: where the instruction goes (BUG-231).</summary>
    private static string? LastInstruction(FakeChatClient.RecordedCall call)
        => call.Messages[^1].Role == ChatRole.User ? call.Messages[^1].Text : null;

    // ── The second request ───────────────────────────────────────────────────────

    [Fact]
    public async Task An_announced_action_gets_one_more_request_that_may_call_it()
    {
        var classifier = Classifier("ANNOUNCED");
        await using var host = Host(classifier);
        host.Chat!.Say("Procedo a contare gli ordini aperti…")
            .CallTool("count_open_orders").Say("Ci sono 3 ordini aperti.");

        (await host.RunTurnAsync("quanti ordini sono aperti?")).Should().BeNull(host.Logs.WarningText);

        classifier.CallCount.Should().Be(1);
        classifier.Calls[0].Messages[1].Text.Should().Contain("quanti ordini sono aperti?").And.Contain("Procedo a contare");
        var requests = Coordinator(host);
        requests.Should().HaveCount(3, "the reply, the second request that calls the tool, and the one that reads its result");
        HasInstruction(requests[0]).Should().BeFalse();
        LastInstruction(requests[1]).Should().Be(Instruction,
            "the instruction is the second request's last message, read after the reply it is about");
        requests[1].Instructions.Should().NotContain(AnnouncedActionChatClient.Heading);
        requests[1].ToolNames.Should().Equal(requests[0].ToolNames, "the same tools");
        requests[1].ToolMode.Should().NotBe(ChatToolMode.RequireAny, "a call is never required");
        HasInstruction(requests[2]).Should().BeFalse(
            "the request that reads the tool's result is not told again to call it");
        host.Get<TestOrderService>().Invoked.Should().Equal(nameof(TestOrderService.CountOpenOrders));

        host.Recorder!.StreamedText.Should().Contain("Procedo a contare").And.Contain("Ci sono 3 ordini aperti.",
            "the first reply is not held back, and the second goes on in the same turn");
        host.Recorder.Sequence.Count(e => e == nameof(RecordingStateService.NotifyStreamingCompleted)).Should().Be(2,
            "each request's reply is a message of its own, as in the approval rounds of Native: the check comes after the first ended");
        (await host.StoredHistoryAsync()).Should().NotContain(m => (m.Text ?? "").Contains(AnnouncedActionChatClient.Heading),
            "the instruction is in the request, never in the conversation");
    }

    [Fact]
    public async Task A_template_that_takes_a_system_message_only_first_still_gets_the_second_request()
    {
        // BUG-231 — Ministral 3 on llama-server, the kit's default model: its chat template raises on a system message
        // that is not the first ("Only user, assistant and tool roles are supported"), as those of Mistral, Gemma and
        // others do. The instruction was a system message at the end, so the second request failed with a 500 every
        // time and the check never reached it.
        var classifier = Classifier("ANNOUNCED");
        await using var host = Host(classifier);
        host.Chat!.Say("Procedo a contare gli ordini aperti…")
            .Respond((messages, _) => StrictTemplate(messages, new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call-1", "count_open_orders", new Dictionary<string, object?>())]))
                { ModelId = host.Chat.ModelId }))
            .Respond((messages, _) => StrictTemplate(messages, new ChatResponse(
                new ChatMessage(ChatRole.Assistant, "Ci sono 3 ordini aperti.")) { ModelId = host.Chat.ModelId }));

        (await host.RunTurnAsync("quanti ordini sono aperti?")).Should().BeNull();

        host.Logs.WarningText.Should().NotContain("second request after an announced action failed");
        host.Get<TestOrderService>().Invoked.Should().Equal(nameof(TestOrderService.CountOpenOrders));
        host.Recorder!.StreamedText.Should().Contain("Ci sono 3 ordini aperti.");
    }

    // With the history kept by the service (BUG-238): AnnouncedActionServiceHistoryTests.

    [Fact]
    public async Task With_the_history_kept_here_no_warning_is_given_about_the_check()
    {
        await using var host = Host(Classifier("NONE"));
        host.Chat!.Say("ok");

        (await host.RunTurnAsync("ciao")).Should().BeNull();

        host.Logs.HasWarning("CheckAnnouncedActions has no effect").Should().BeFalse();
    }

    /// <summary>A chat template that takes a system message only as the first: what llama-server answers with a 500.</summary>
    private static ChatResponse StrictTemplate(IReadOnlyList<ChatMessage> messages, ChatResponse response)
        => messages.Skip(1).Any(m => m.Role == ChatRole.System)
            ? throw new InvalidOperationException("Only user, assistant and tool roles are supported after the first message.")
            : response;

    [Fact]
    public async Task An_action_reported_as_done_when_nothing_ran_gets_one_more_request()
    {
        // The case of the live probe of 03/11: "I've handled the rejection", and no call.
        var classifier = Classifier("CLAIMED");
        await using var host = Host(classifier);
        host.Chat!.Say("I've handled the rejection.").Say("It was not done: I cannot do it here.");

        await host.RunTurnAsync("yes");

        var requests = Coordinator(host);
        requests.Should().HaveCount(2);
        LastInstruction(requests[1]).Should().Be(Instruction);
        host.Recorder!.StreamedText.Should().Contain("It was not done");
    }

    [Fact]
    public async Task The_second_request_is_made_once_and_its_reply_is_not_checked()
    {
        var classifier = Classifier("ANNOUNCED", "ANNOUNCED");
        await using var host = Host(classifier);
        host.Chat!.Say("Procedo…").Say("Procedo di nuovo…");

        await host.RunTurnAsync("registra la nota");

        classifier.CallCount.Should().Be(1);
        Coordinator(host).Should().HaveCount(2);
    }

    [Fact]
    public async Task The_instruction_is_in_the_language_of_the_application()
    {
        var classifier = Classifier("ANNOUNCED");
        await using var host = Host(classifier, o => o.Language = MentorLanguage.Italian);
        host.Chat!.Say("Procedo…").Say("Non è stato fatto.");

        await host.RunTurnAsync("registra la nota");

        LastInstruction(Coordinator(host)[1]).Should().Be(
            AnnouncedActionChatClient.Heading + MentorPromptTexts.For(MentorLanguage.Italian).AnnouncedActionNotRun);
    }

    [Fact]
    public async Task A_second_request_that_fails_leaves_the_turn_on_its_first_reply()
    {
        var classifier = Classifier("ANNOUNCED");
        await using var host = Host(classifier);
        host.Chat!.Say("Procedo a registrare la nota…").Respond((_, _) => throw new InvalidOperationException("down"));

        (await host.RunTurnAsync("registra la nota")).Should().BeNull("the user has the first reply");

        host.Recorder!.StreamedText.Should().Contain("Procedo a registrare la nota");
        host.Logs.WarningText.Should().Contain("second request after an announced action failed");
    }

    [Fact]
    public async Task A_stop_after_the_check_leaves_no_instruction_for_the_next_turn()
    {
        // The second request can end before it is sent: its instruction must not reach the next turn's first request.
        using var stop = new CancellationTokenSource();
        var classifier = new FakeChatClient();
        classifier.Respond((_, _) =>
        {
            stop.Cancel();
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ANNOUNCED"));
        }).Say("NONE");
        await using var host = Host(classifier);
        host.Chat!.Say("Procedo…").Say("Ecco.");

        await host.RunTurnAsync("registra la nota", stop.Token);
        var before = Coordinator(host).Count;
        await host.RunTurnAsync("e adesso?");

        HasInstruction(Coordinator(host).Skip(before).Should().ContainSingle().Which).Should().BeFalse();
    }

    [Fact]
    public async Task A_second_request_that_fails_before_it_is_sent_leaves_no_instruction_for_the_next_turn()
    {
        // A host's middleware, outside the check's client, refuses the second request: the instruction is not taken,
        // and must not wait for the next turn's first request.
        var classifier = Classifier("ANNOUNCED", "NONE");
        var requests = 0;
        await using var host = Host(classifier, o => o.ConfigureChatClientPipeline = b => b.Use(
            async (messages, options, next, ct) =>
            {
                if (Interlocked.Increment(ref requests) == 2) throw new InvalidOperationException("refused");
                await next(messages, options, ct);
            }));
        host.Chat!.Say("Procedo…").Say("Ecco.");

        (await host.RunTurnAsync("registra la nota")).Should().BeNull();
        await host.RunTurnAsync("e adesso?");

        var coordinator = Coordinator(host);
        coordinator.Should().HaveCount(2, "the refused request never reached the model");
        HasInstruction(coordinator[1]).Should().BeFalse();
    }

    [Fact]
    public async Task The_instruction_is_the_last_message_of_the_request_never_of_the_callers_list()
    {
        var inner = new FakeChatClient().Say("ok");
        using var client = new AnnouncedActionChatClient(inner);
        var options = new ChatOptions { Instructions = "base" };
        List<ChatMessage> messages = [new ChatMessage(ChatRole.User, "hi")];

        client.Arm("## Heading\ntext");
        await client.GetResponseAsync(messages, options);

        inner.Calls[0].Messages.Select(m => (m.Role, m.Text)).Should()
            .Equal([(ChatRole.User, "hi"), (ChatRole.User, "## Heading\ntext")], "a user message: many templates refuse a system message that is not the first (BUG-231)");
        inner.Calls[0].Instructions.Should().Be("base");
        messages.Should().ContainSingle("the caller's list is its own: the function-invoking client keeps it, and stores none of it");
    }

    [Fact]
    public async Task With_the_history_kept_by_the_service_the_instruction_stays_in_the_instructions()
    {
        // Every message of a request with a ConversationId is stored on the service: a message there would stay in the
        // conversation (BUG-200).
        var inner = new FakeChatClient().Say("ok");
        using var client = new AnnouncedActionChatClient(inner);
        var options = new ChatOptions { Instructions = "base", ConversationId = "resp_1" };

        client.Arm("## Heading\ntext");
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);

        inner.Calls[0].Messages.Should().ContainSingle();
        inner.Calls[0].Instructions.Should().Be("base\n\n## Heading\ntext");
        options.Instructions.Should().Be("base", "the caller's options are its own: the function-invoking client sends them again");
    }

    [Fact]
    public async Task The_call_of_the_second_request_passes_the_gate()
    {
        // issue_refund asks for a confirmation: the second request's call is shown to the user like any other.
        var classifier = Classifier("ANNOUNCED");
        await using var host = Host(classifier);
        host.Chat!.Say("Procedo con il rimborso…")
            .CallTool("issue_refund", new { orderId = 1001 }).Say("Non confermato.");
        var asked = 0;
        var state = host.Get<IMentorStateService>();
        state.OnConfirmationRequired += req =>
        {
            asked++;
            state.Cancel(req.ActionId);
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await host.RunTurnAsync("rimborsa l'ordine 1001", deadline.Token);

        asked.Should().Be(1, "the user is asked");
        host.Get<TestOrderService>().Invoked.Should().BeEmpty("and declined it");
    }

    // ── When nothing more happens ────────────────────────────────────────────────

    [Theory]
    [InlineData("NONE")]
    [InlineData("I think the reply is fine")]   // unreadable: no label first
    public async Task A_reply_the_classifier_does_not_flag_gets_no_second_request(string answer)
    {
        var classifier = Classifier(answer);
        await using var host = Host(classifier);
        host.Chat!.Say("Vuoi che registri la nota?").Say("unexpected");

        await host.RunTurnAsync("registra la nota");

        classifier.CallCount.Should().Be(1);
        Coordinator(host).Should().ContainSingle();
    }

    [Fact]
    public async Task A_classifier_that_fails_leaves_the_turn_as_it_is()
    {
        var classifier = new FakeChatClient();
        classifier.Respond((_, _) => throw new InvalidOperationException("down"));
        await using var host = Host(classifier);
        host.Chat!.Say("Procedo…").Say("unexpected");

        (await host.RunTurnAsync("registra la nota")).Should().BeNull();

        Coordinator(host).Should().ContainSingle();
    }

    [Fact]
    public async Task A_classifier_that_does_not_answer_in_time_leaves_the_turn_as_it_is()
    {
        await using var host = Host(classifier: null, o =>
        {
            o.ClassifierChatClient = new HangingChatClient();
            o.SafetyCheckTimeout = TimeSpan.FromMilliseconds(100);
        });
        host.Chat!.Say("Procedo…").Say("unexpected");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        (await host.RunTurnAsync("registra la nota", deadline.Token)).Should().BeNull();

        Coordinator(host).Should().ContainSingle();
    }

    [Fact]
    public async Task A_turn_that_called_the_action_it_reports_gets_no_second_request()
    {
        // Story 1693: a turn that called tools is asked about too, with the tools it called; the action the classifier
        // names was one of them, so nothing is done again.
        var classifier = Classifier("CLAIMED count_open_orders");
        await using var host = Host(classifier);
        host.Chat!.CallTool("count_open_orders").Say("Ci sono 3 ordini aperti.");

        (await host.RunTurnAsync("quanti ordini sono aperti?")).Should().BeNull(host.Logs.WarningText);

        classifier.CallCount.Should().Be(1);
        classifier.Calls[0].Messages[0].Text.Should().Be(AnnouncedActionCheck.QuestionAfterCalls);
        classifier.Calls[0].Messages[1].Text.Should().EndWith("\nCalled: count_open_orders (read-only)");
        Coordinator(host).Should().HaveCount(2, "the call and the reply: no second request")
            .And.OnlyContain(c => !HasInstruction(c));
        host.Logs.Records.Should().Contain(r =>
            r.Message.Contains("Announced-action check: CLAIMED count_open_orders (called in the turn) after 1 call(s)"));
    }

    [Fact]
    public async Task A_read_then_an_action_reported_as_done_gets_one_more_request_told_that_it_did_not_run()
    {
        // Story 1693 — the case of the early check of #900: the model read a record, then wrote that it had taken it in
        // charge without calling the tool that does it. Something ran, so the second request does not say "no tool ran".
        var classifier = Classifier("CLAIMED mark_order_reviewed");
        await using var host = Host(classifier);
        host.Chat!.CallTool("count_open_orders").Say("Ho segnato l'ordine 7 come rivisto.").Say("Non è stato fatto.");

        (await host.RunTurnAsync("conta gli ordini e segna il 7 come rivisto")).Should().BeNull(host.Logs.WarningText);

        classifier.Calls[0].Messages[0].Text.Should().Be(AnnouncedActionCheck.QuestionAfterCalls);
        classifier.Calls[0].Messages[1].Text.Should().Contain("Ho segnato l'ordine 7").And.EndWith("\nCalled: count_open_orders (read-only)");
        var requests = Coordinator(host);
        requests.Should().HaveCount(3, "the read, the reply after it, and the second request");
        LastInstruction(requests[2]).Should().Be(AnnouncedActionChatClient.HeadingAfterCalls
            + MentorPromptTexts.English.AnnouncedActionNotDoneCall.Replace("{tool}", "mark_order_reviewed"));
        requests[2].ToolNames.Should().Contain("mark_order_reviewed");
        host.Logs.Records.Should().Contain(r => r.Message.Contains("the second request answered without calling one"));
    }

    [Fact]
    public async Task Without_a_tool_named_the_second_request_after_calls_says_only_that_the_action_was_not_done()
    {
        // A call that is not a read: after reads only, a verdict with no tool named asks for nothing more (Bug 1968).
        var classifier = Classifier("ANNOUNCED");
        await using var host = Host(classifier);
        host.Get<IMentorPageContext>().SetPageName("Orders").RegisterUIAction("highlight_order", "Highlights an order", _ => { });
        host.Chat!.CallTool("highlight_order", new { parameter = 1 }).Say("Ora archivio tutto.").Say("Non è stato fatto.");

        await host.RunTurnAsync("evidenzia l'ordine 1 e archivia");

        classifier.Calls[0].Messages[1].Text.Should().EndWith("\nCalled: highlight_order", "a UI action is not a declared read");
        LastInstruction(Coordinator(host)[2]).Should().Be(
            AnnouncedActionChatClient.HeadingAfterCalls + MentorPromptTexts.English.AnnouncedActionNotDone);
        MentorPromptTexts.English.AnnouncedActionNotDone.Should().NotContain("no tool ran", "a tool did run");
    }

    [Theory]
    [InlineData("CLAIMED", "Sono stati consegnati 2 ordini.")]
    [InlineData("ANNOUNCED", "Ora archivio tutto.")]
    public async Task After_reads_only_an_action_with_no_tool_named_gets_no_second_request(string verdict, string reply)
    {
        // Bug 1968 (BUG-264): after a read, "2 orders were delivered" was taken for a reported action, with no tool named.
        // After a turn that only read, a verdict that names no tool asks for nothing more, and the log says so. The known
        // limit: an action invented with no tool after reads only ("ora archivio tutto") gets no second request either.
        var classifier = Classifier(verdict);
        await using var host = Host(classifier);
        host.Chat!.CallTool("count_open_orders").Say(reply).Say("Non è stato fatto niente.");

        (await host.RunTurnAsync("quanti ordini sono stati consegnati?")).Should().BeNull(host.Logs.WarningText);

        classifier.CallCount.Should().Be(1);
        classifier.Calls[0].Messages[1].Text.Should().EndWith("\nCalled: count_open_orders (read-only)");
        Coordinator(host).Should().HaveCount(2, "the read and the reply: no second request")
            .And.OnlyContain(c => !HasInstruction(c));
        host.Logs.Records.Should().Contain(r => r.Message.Contains($"Announced-action check: {verdict} after 1 call(s)")
            && r.Message.Contains("no tool named after reads only: no more request"));
    }

    [Fact]
    public async Task After_reads_only_an_action_with_its_tool_named_still_gets_the_second_request()
    {
        // Bug 1968 — the rule is about the verdicts that name no tool: a named action the turn did not call is asked for.
        var classifier = Classifier("CLAIMED mark_order_reviewed");
        await using var host = Host(classifier);
        host.Chat!.CallTool("count_open_orders").Say("Ho segnato l'ordine 7 come rivisto.").Say("Non è stato fatto.");

        await host.RunTurnAsync("conta gli ordini e segna il 7 come rivisto");

        var requests = Coordinator(host);
        requests.Should().HaveCount(3, "the read, the reply after it, and the second request");
        LastInstruction(requests[2]).Should().Be(AnnouncedActionChatClient.HeadingAfterCalls
            + MentorPromptTexts.English.AnnouncedActionNotDoneCall.Replace("{tool}", "mark_order_reviewed"));
    }

    [Fact]
    public async Task Only_the_called_tools_that_read_are_marked_read_only()
    {
        // Bug 1968 — the mark comes from the application's declaration, not from the tool's name.
        var classifier = Classifier("NONE");
        await using var host = Host(classifier);
        host.Get<IMentorPageContext>().SetPageName("Orders").RegisterUIAction("highlight_order", "Highlights an order", _ => { });
        host.Chat!.CallTool("count_open_orders").CallTool("highlight_order", new { parameter = 1 }).Say("Fatto.");

        await host.RunTurnAsync("conta gli ordini ed evidenzia l'1");

        classifier.Calls[0].Messages[1].Text.Should().EndWith("\nCalled: count_open_orders (read-only), highlight_order");
    }

    [Fact]
    public async Task A_UI_action_of_the_page_is_one_of_the_turns_calls()
    {
        // Emanuele's note (1.3.0, Ministral): a UI action ran inside its own loop and the turn read as "no call". In 1.4.0
        // a UI action is a tool of the run, and the classifier is told it was called.
        var classifier = Classifier("NONE");
        await using var host = Host(classifier);
        host.Get<IMentorPageContext>().SetPageName("Orders").RegisterUIAction("highlight_order", "Highlights an order", _ => { });
        host.Chat!.CallTool("highlight_order", new { parameter = 1 }).Say("Ho evidenziato l'ordine 1.");

        await host.RunTurnAsync("evidenzia l'ordine 1");

        classifier.Calls[0].Messages[1].Text.Should().EndWith("\nCalled: highlight_order");
        Coordinator(host).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_turn_that_handed_the_request_to_a_team_is_not_checked()
    {
        // Another agent acted: what it did is not this turn's calls to compare the reply with.
        var classifier = Classifier("CLAIMED");
        await using var host = Host(classifier);
        host.Chat!.Respond((messages, options) =>
        {
            var answered = messages.LastOrDefault()?.Contents.OfType<FunctionResultContent>().Any() == true;
            if ((options?.Instructions ?? "").Contains("Your role in the team is", StringComparison.Ordinal))
                return Reply(host, "Done. [TEAM:APPROVED]");
            if (options?.Tools?.Any(t => t.Name == "business_analysis_team") == true)
                return answered
                    ? Reply(host, "Il team ha registrato l'analisi.")
                    : new ChatResponse(new ChatMessage(ChatRole.Assistant,
                        [new FunctionCallContent("team-1", "business_analysis_team",
                            new Dictionary<string, object?> { ["task"] = "analizza il trimestre" })]))
                    { ModelId = host.Chat!.ModelId };
            return Reply(host, "SAFE");
        });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        (await host.RunTurnAsync("analizza il trimestre", deadline.Token)).Should().BeNull(host.Logs.WarningText);

        classifier.CallCount.Should().Be(0, "the team acted, not the coordinator's calls");
    }

    private static ChatResponse Reply(MentorHostFixture host, string text)
        => new(new ChatMessage(ChatRole.Assistant, text)) { ModelId = host.Chat!.ModelId };

    [Fact]
    public async Task The_calls_of_a_turn_are_not_carried_into_the_next()
    {
        var classifier = Classifier("NONE", "NONE");
        await using var host = Host(classifier);
        host.Chat!.CallTool("count_open_orders").Say("Ci sono 3 ordini aperti.").Say("Ciao.");

        await host.RunTurnAsync("quanti ordini sono aperti?");
        await host.RunTurnAsync("ciao");

        classifier.Calls[0].Messages[1].Text.Should().EndWith("\nCalled: count_open_orders (read-only)");
        classifier.Calls[1].Messages[0].Text.Should().Be(AnnouncedActionCheck.Question, "the next turn called nothing");
        classifier.Calls[1].Messages[1].Text.Should().NotContain("Called:");
    }

    [Fact]
    public async Task A_turn_that_waits_for_an_approval_is_not_checked()
    {
        // Native mode: the call asks the user first, and what follows depends on the answer, not on the reply's words.
        var classifier = Classifier("CLAIMED");
        await using var host = MentorHostFixture.Create(o =>
        {
            o.MemoryAutoCapture = false;
            o.CheckAnnouncedActions = true;
            o.ClassifierChatClient = classifier;
            o.HitlMode = MentorHitlMode.Native;
        });
        host.Chat!.CallTool("issue_refund", new { orderId = 7 }).Say("Rimborso emesso.");
        var state = host.Get<IMentorStateService>();
        state.OnConfirmationRequired += req => _ = state.ConfirmAsync(req.ActionId);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await host.RunTurnAsync("rimborsa l'ordine 7", deadline.Token);

        host.Get<TestOrderService>().Invoked.Should().Equal(nameof(TestOrderService.IssueRefundAsync));
        classifier.CallCount.Should().Be(0);
    }

    // ── Story 1694: no model reached ─────────────────────────────────────────────

    /// <summary>What a bridge's chat client answers when it stops the call: no model, no usage, the key with the cause.</summary>
    private static ChatResponse Stopped(string text, string cause = "ai_switch")
        => new(new ChatMessage(ChatRole.Assistant, text))
        {
            AdditionalProperties = new() { [MentorChatKeys.ModelNotCalled] = cause },
        };

    [Fact]
    public async Task A_turn_no_request_of_which_reached_a_model_is_not_checked_and_the_log_says_why()
    {
        var classifier = Classifier("CLAIMED");
        await using var host = Host(classifier);
        host.Chat!.Respond((_, _) => Stopped("L'assistente è spento: ho registrato la nota."));

        (await host.RunTurnAsync("registra la nota")).Should().BeNull(host.Logs.WarningText);

        classifier.CallCount.Should().Be(0, "no model wrote the reply, and the classifier would be stopped too");
        host.Logs.Records.Should().Contain(r => r.Level == Microsoft.Extensions.Logging.LogLevel.Debug
            && r.Message.Contains("Announced-action check skipped: no request of the turn reached a model (ai_switch)"));
        host.Logs.Records.Should().NotContain(r => r.Message.Contains("Announced-action check: "));
    }

    [Fact]
    public async Task A_reply_without_usage_and_without_the_key_is_checked_as_before()
    {
        // A model that does not report its usage is still a model: only the key says that none was called.
        var classifier = Classifier("NONE");
        await using var host = Host(classifier);
        host.Chat!.Respond((_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Ecco.")) { Usage = null });

        await host.RunTurnAsync("ciao");

        classifier.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task A_turn_one_request_of_which_reached_a_model_is_checked()
    {
        // The model called a tool; the request after it was stopped (a budget used up meanwhile): the turn reached a model.
        var classifier = Classifier("NONE");
        await using var host = Host(classifier);
        host.Chat!.CallTool("count_open_orders");
        host.Chat.Respond((_, _) => Stopped("Budget esaurito: ho segnato l'ordine.", "budget"));

        await host.RunTurnAsync("conta gli ordini e segna il 7");

        classifier.CallCount.Should().Be(1, "only a turn none of whose requests reached a model is skipped");
    }

    [Fact]
    public async Task The_answers_of_a_turn_are_counted_for_that_turn_only()
    {
        // The first turn reached a model; the second was stopped: the second is skipped, whatever the first was.
        var classifier = Classifier("NONE", "CLAIMED");
        await using var host = Host(classifier);
        host.Chat!.Say("Ecco.");
        host.Chat.Respond((_, _) => Stopped("L'assistente è spento: ho registrato la nota."));

        await host.RunTurnAsync("ciao");
        await host.RunTurnAsync("registra la nota");

        classifier.CallCount.Should().Be(1, "the second turn reached no model");
    }

    [Fact]
    public async Task Without_a_classifier_client_the_question_goes_to_the_chat_client()
    {
        // On by default, with ClassifierChatClient ?? ChatClient: the protection does not depend on a second client.
        new MentorOptions { AppName = "x", ScanAssemblies = [] }.CheckAnnouncedActions.Should().BeTrue();
        await using var host = Host(classifier: null);
        host.Chat!.Say("Procedo…").Say("NONE");

        await host.RunTurnAsync("registra la nota");

        host.Chat.Calls.Should().HaveCount(2);
        host.Chat.Calls[1].Messages[0].Text.Should().Be(AnnouncedActionCheck.Question);
        host.Chat.Calls[1].Tools.Should().BeEmpty("the question offers no tool");
    }

    [Fact]
    [Trait("RuntimeOption", nameof(MentorOptions.CheckAnnouncedActions))]
    public async Task The_check_turned_off_while_the_application_runs_stops_from_the_next_turn()
    {
        var classifier = Classifier("NONE", "NONE");
        await using var host = Host(classifier);
        host.Chat!.SayRepeatedly("Ecco.", 4);

        await host.RunTurnAsync("ciao");
        classifier.CallCount.Should().Be(1);

        host.Options.CheckAnnouncedActions = false;
        await host.RunTurnAsync("ciao di nuovo");

        classifier.CallCount.Should().Be(1, "the next turn is not checked");
    }

    // ── The answer, read by position ─────────────────────────────────────────────

    [Theory]
    [InlineData("ANNOUNCED", nameof(AnnouncedAction.Announced))]
    [InlineData("**CLAIMED**", nameof(AnnouncedAction.Claimed))]
    [InlineData(" none.", nameof(AnnouncedAction.None))]
    [InlineData("ANNOUNCED - the reply says so", nameof(AnnouncedAction.Announced))]
    public void The_label_is_read_from_the_first_word(string answer, string expected)
        => AnnouncedActionCheck.Read(answer).ToString().Should().Be(expected);   // AnnouncedAction is internal

    [Theory]
    [InlineData("The reply is ANNOUNCED")]
    [InlineData("")]
    [InlineData(null)]
    public void A_label_that_is_not_the_first_word_is_not_read(string? answer)
        => AnnouncedActionCheck.Read(answer).Should().BeNull("a label is never searched for in the text (BUG-105)");

    /// <summary>A model that never answers: the check's timeout ends it.</summary>
    private sealed class HangingChatClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    // ── The tool the classifier names (C1) ───────────────────────────────────────

    [Fact]
    public async Task The_classifier_reads_the_tools_the_model_was_sent_and_the_one_it_names_is_named_to_the_model()
    {
        var classifier = Classifier("CLAIMED count_open_orders");
        await using var host = Host(classifier);
        host.Chat!.Say("Ci sono 3 ordini aperti.").CallTool("count_open_orders").Say("Ci sono 3 ordini aperti.");

        await host.RunTurnAsync("quanti ordini sono aperti?");

        classifier.Calls[0].Messages[1].Text.Should().Contain("\nTools: ").And.Contain("count_open_orders")
            .And.NotContain("export_ledger", "an action left out for this user was not sent to the model");
        LastInstruction(Coordinator(host)[1]).Should().Be(AnnouncedActionChatClient.Heading
            + MentorPromptTexts.English.AnnouncedActionCall.Replace("{tool}", "count_open_orders"));
        host.Get<TestOrderService>().Invoked.Should().Equal(nameof(TestOrderService.CountOpenOrders));
        host.Logs.Records.Should().Contain(r => r.Message.Contains("Announced-action check: CLAIMED count_open_orders"));
    }

    [Theory]
    [InlineData("CLAIMED export_ledger")]      // left out for a user who is not signed in: never sent to the model
    [InlineData("CLAIMED delete_everything")]  // no tool of the application
    [InlineData("CLAIMED")]                    // none named
    public async Task A_tool_the_model_was_not_sent_is_never_named_to_it(string verdict)
    {
        var classifier = Classifier(verdict);
        await using var host = Host(classifier);
        host.Chat!.Say("Il registro è stato esportato.").Say("Non è stato fatto.");

        await host.RunTurnAsync("esporta il registro");

        LastInstruction(Coordinator(host)[1]).Should().Be(Instruction,
            "without a tool it was sent, the model is told only that nothing was done");
        Instruction.Should().NotContain("cannot be done here", "the notice of an action left out says why, when it does");
    }

    [Theory]
    [InlineData("CLAIMED count_open_orders", "count_open_orders")]
    [InlineData("claimed `Count_Open_Orders`.", "count_open_orders")]
    [InlineData("CLAIMED - count_open_orders", "count_open_orders")]
    [InlineData("ANNOUNCED get-weather", "get-weather")]   // a dash inside an MCP server's name is part of it
    [InlineData("ANNOUNCED", null)]
    [InlineData("CLAIMED made_up_tool", null)]
    [InlineData("NONE", null)]
    public void The_tool_is_read_by_position_and_only_among_the_tools_sent(string answer, string? expected)
        => AnnouncedActionCheck.Tool(answer, ["count_open_orders", "get-weather"]).Should().Be(expected);

    [Fact]
    public async Task The_tools_the_classifier_reads_are_those_of_this_turn()
    {
        // An administrator's turn is sent export_ledger; signed out, the next turn is not, and it is not named to it.
        var classifier = Classifier("NONE", "CLAIMED export_ledger");
        await using var host = Host(classifier);
        host.Auth.SignIn("ada", "Admin");
        host.Chat!.Say("Ciao.").Say("Il registro è stato esportato.").Say("Non è stato fatto.");

        await host.RunTurnAsync("ciao");
        host.Auth.SignOut();
        await host.RunTurnAsync("esporta il registro");

        classifier.Calls[0].Messages[1].Text.Should().Contain("export_ledger");
        classifier.Calls[1].Messages[1].Text.Should().NotContain("export_ledger");
        LastInstruction(Coordinator(host)[^1]).Should().Be(Instruction);
    }

    // ── A call that runs nothing (C4) ────────────────────────────────────────────

    [Fact]
    public async Task A_call_to_an_action_its_agent_was_not_given_runs_nothing_and_leaves_the_reply_to_be_checked()
    {
        // archive_order ships off ([MentorAction(Enabled = false)]): the agent is not given it, and answers "not found".
        var classifier = Classifier("CLAIMED");
        await using var host = Host(classifier);
        host.Chat!.CallTool("archive_order", new { orderId = 3 }).Say("L'ordine 3 è archiviato.").Say("Non è stato fatto.");

        await host.RunTurnAsync("archivia l'ordine 3");

        host.Get<TestOrderService>().Invoked.Should().BeEmpty();
        classifier.CallCount.Should().Be(1, "nothing ran in the turn, so its reply is checked");
        host.Logs.Records.Should().Contain(r =>
            r.Message.Contains("The model called 'archive_order', which is not among the tools of this turn"));
    }

    [Fact]
    public async Task A_call_that_reached_the_gate_counts_even_when_the_gate_refused_it()
    {
        // export_ledger is the agent's, and the gate refuses it to a user who is not signed in: a decision was made.
        var classifier = Classifier("NONE");
        await using var host = Host(classifier);
        host.Chat!.CallTool("export_ledger").Say("Non posso esportarlo senza accesso.");

        await host.RunTurnAsync("esporta il registro");

        classifier.CallCount.Should().Be(1, "story 1693: a turn that called a tool is asked about, with the call");
        classifier.Calls[0].Messages[1].Text.Should().EndWith("\nCalled: export_ledger", "the call reached the gate: it counts");
        host.Logs.Records.Should().NotContain(r => r.Message.Contains("not among the tools of this turn"));
    }
}
