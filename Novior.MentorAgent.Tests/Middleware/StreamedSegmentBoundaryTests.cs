using FluentAssertions;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.Extensions.AI;
using Xunit;

namespace Novior.MentorAgent.Tests.Middleware;

/// <summary>
/// One turn is often several model responses: some text, a tool call, then more text once the result
/// is back. The widget renders them into a single bubble — and the stream carries no boundary between
/// them, so the join is the library's to make (BUG-062).
///
/// <para>
/// Found live on rc.4: <i>"Procedo ora a recuperare i dati.Il catalogo attuale…"</i>, on every turn
/// whose model wrote a sentence before acting — which the prompt <em>requires</em> before any
/// confirmed action, at every mentorship level. The visible damage is a missing space; the real
/// damage is Markdown: a second response that opens with a table or a heading no longer starts a
/// line, so the renderer shows the pipes and the hashes instead of the table and the heading.
/// </para>
/// </summary>
public sealed class StreamedSegmentBoundaryTests
{
    /// <summary>A response that writes a sentence and then asks for an ungated tool.</summary>
    private static ChatResponse TextThenTool(string text)
        => new(new ChatMessage(ChatRole.Assistant,
            [new TextContent(text), new FunctionCallContent("call-1", "count_open_orders", new Dictionary<string, object?>())]))
        {
            ModelId = "fake-model",
            Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 },
        };

    private static async Task<string> StreamedAsync(string before, string after,
        Action<Novior.MentorAgent.Options.MentorOptions>? configure = null)
    {
        await using var host = MentorHostFixture.Create(configure, withRecorder: true);
        host.Chat!.Respond((_, _) => TextThenTool(before)).Say(after);

        var error = await host.RunTurnAsync("quanti ordini aperti?");
        error.Should().BeNull();

        return string.Concat(host.Recorder!.Log
            .Where(e => e.Event == nameof(RecordingStateService.NotifyStreamingChunk))
            .Select(e => e.Args[0] as string));
    }

    [Fact]
    public async Task Text_after_a_tool_call_starts_a_new_paragraph()
    {
        var streamed = await StreamedAsync("Recupero i dati.", "Il catalogo contiene 8 prodotti.");

        streamed.Should().NotContain("dati.Il", "two responses glued into one word is the defect");
        streamed.Should().Contain("Recupero i dati.\n\nIl catalogo contiene 8 prodotti.");
    }

    [Fact]
    public async Task A_table_that_opens_the_second_response_still_starts_a_line()
    {
        // The Markdown case — the reason this is not cosmetic. A pipe row that does not start a line
        // is not a table row.
        var streamed = await StreamedAsync("Controllo il catalogo.", "| Nome | Prezzo |\n|---|---|\n| iPad Air | 749,99 |");

        streamed.Should().Contain("catalogo.\n\n| Nome | Prezzo |");
    }

    [Fact]
    public async Task A_first_response_that_already_ends_a_line_is_not_padded_further()
    {
        // No stacking: the boundary is only supplied when the text does not already provide one.
        var streamed = await StreamedAsync("Recupero i dati.\n", "Il catalogo contiene 8 prodotti.");

        streamed.Should().Contain("Recupero i dati.\nIl catalogo contiene 8 prodotti.");
    }

    [Fact]
    public async Task A_turn_with_a_single_response_is_streamed_exactly_as_written()
    {
        // The control. Only a boundary between responses is marked; nothing is inserted inside one.
        await using var host = MentorHostFixture.Create(withRecorder: true);
        host.Chat!.Say("Una risposta sola, senza strumenti. Seconda frase.");

        await host.RunTurnAsync("ciao");

        string.Concat(host.Recorder!.Log
                .Where(e => e.Event == nameof(RecordingStateService.NotifyStreamingChunk))
                .Select(e => e.Args[0] as string))
            .Should().Be("Una risposta sola, senza strumenti. Seconda frase.");
    }

    /// <summary>A response that writes a sentence and then asks for an action the blocking gate confirms.</summary>
    private static ChatResponse TextThenGatedTool(string text)
        => new(new ChatMessage(ChatRole.Assistant,
            [new TextContent(text), new FunctionCallContent("call-refund", "issue_refund", new Dictionary<string, object?> { ["orderId"] = 7 })]))
        {
            ModelId = "fake-model",
            Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 },
        };

    /// <summary>
    /// Runs a turn whose banners the user approves, and returns what the screen was told, in order: "chunk:…" for each
    /// chunk and "end" for each message closed. The state service is the real one: the gate waits on it.
    /// </summary>
    private static async Task<List<string>> ApprovedTurnAsync(
        Action<FakeChatClient> script, Action<Novior.MentorAgent.Options.MentorOptions>? configure = null)
    {
        await using var host = MentorHostFixture.Create(o =>
        {
            o.CheckAnnouncedActions = false;
            o.MemoryAutoCapture = false;
            configure?.Invoke(o);
        });
        script(host.Chat!);
        var state = host.Get<IMentorStateService>();
        var seen = new List<string>();
        state.OnStreamingChunk += chunk => { lock (seen) seen.Add("chunk:" + chunk); };
        state.OnStreamingCompleted += () => { lock (seen) seen.Add("end"); };
        state.OnConfirmationRequired += req => _ = state.ConfirmAsync(req.ActionId);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        (await host.RunTurnAsync("rimborsa l'ordine 7", deadline.Token)).Should().BeNull();
        lock (seen) return [.. seen];
    }

    /// <summary>The messages the widget builds: the chunks up to each end, joined; an end with no chunk is no message.</summary>
    private static List<string> MessagesOf(List<string> seen)
    {
        var messages = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var e in seen)
        {
            if (e.StartsWith("chunk:", StringComparison.Ordinal)) current.Append(e["chunk:".Length..]);
            else if (current.Length > 0) { messages.Add(current.ToString()); current.Clear(); }
        }
        return messages;
    }

    private static void RefundThenReply(FakeChatClient chat)
        => chat.Respond((_, _) => TextThenGatedTool("Rimborso l'ordine 7 dopo la tua conferma.")).Say("Rimborso fatto.");

    [Fact]
    public async Task After_the_gate_closed_the_message_the_reply_opens_no_paragraph_break()
    {
        // BUG-269: the blocking gate closes the message on screen before its banner, so the user reads the explanation
        // first; the reply after the approval is a new message. It opened with "\n\n", the boundary of BUG-062.
        var messages = MessagesOf(await ApprovedTurnAsync(RefundThenReply));

        messages.Should().Equal("Rimborso l'ordine 7 dopo la tua conferma.", "Rimborso fatto.");
    }

    [Fact]
    public async Task In_the_message_after_an_approval_a_further_tool_call_is_still_a_paragraph_break()
    {
        // The new message starts clean once, not for the rest of the turn: BUG-062's boundary still holds inside it.
        var messages = MessagesOf(await ApprovedTurnAsync(chat => chat
            .Respond((_, _) => TextThenGatedTool("Rimborso l'ordine 7 dopo la tua conferma."))
            .Respond((_, _) => TextThenTool("Rimborso fatto."))
            .Say("Restano 3 ordini aperti.")));

        messages.Should().Equal("Rimborso l'ordine 7 dopo la tua conferma.", "Rimborso fatto.\n\nRestano 3 ordini aperti.");
    }

    [Fact]
    public async Task Buffered_for_moderation_the_turn_after_an_approval_keeps_its_paragraph_break()
    {
        // Moderated, nothing reached the screen before the banner: the turn is one message, and its two responses
        // are still two paragraphs.
        var messages = MessagesOf(await ApprovedTurnAsync(RefundThenReply, o => o.OutputGuardrail = (_, _) => Task.FromResult(true)));

        messages.Should().Equal("Rimborso l'ordine 7 dopo la tua conferma.\n\nRimborso fatto.");
    }

    [Fact]
    public async Task The_boundary_survives_output_moderation()
    {
        // With a moderator the reply is buffered and emitted in one piece; it must be the same text
        // the live stream would have shown, boundary included.
        var streamed = await StreamedAsync("Recupero i dati.", "Il catalogo contiene 8 prodotti.",
            o => o.OutputGuardrail = (_, _) => Task.FromResult(true));

        streamed.Should().Contain("Recupero i dati.\n\nIl catalogo contiene 8 prodotti.");
    }
}
