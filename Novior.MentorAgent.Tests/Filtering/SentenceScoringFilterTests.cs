using FluentAssertions;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Middleware;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Novior.MentorAgent.Tests.Filtering;

/// <summary>
/// BUG-306: a message with two requests lost the second action. The filter scored the whole message with one vector,
/// which the first request dominated: "How many orders are pending? Then log the note 'reviewed' on order 1004." sent
/// count_pending_orders and not log_order_note, and the model said it could not write the note. Each sentence of a
/// message with more than one is now scored on its own too, and an action takes its best score.
/// </summary>
public sealed class SentenceScoringFilterTests
{
    private const string Count = "How many orders are pending?";
    private const string Note = "Then log the note 'reviewed' on order 1004.";
    private const string Compound = Count + " " + Note;
    private const string Search = "Search the web for today's courier strikes.";

    private static readonly AIFunction CountPending =
        AIFunctionFactory.Create(() => 12, "count_pending_orders", "Counts the orders waiting to be shipped");

    private static readonly AIFunction LogNote =
        AIFunctionFactory.Create((int orderId, string note) => "ok", "log_order_note", "Writes a note on an order");

    private static readonly string SearchText = HostedToolCatalog.Describe(new HostedWebSearchTool())!.Value.Text;
    private static readonly string ImageText = HostedToolCatalog.Describe(new HostedImageGenerationTool())!.Value.Text;

    private static string RelevanceText(AIFunction f) => $"{f.Name}: {f.Description}";

    /// <summary>
    /// The geometry of the case: the read, the question and the whole message on axis 0; the note action and the
    /// sentence that asks for it on axis 1. Scored whole, the message has cosine 0 with log_order_note.
    /// </summary>
    private static FakeEmbeddingGenerator Geometry() => new FakeEmbeddingGenerator()
        .OnAxis(RelevanceText(CountPending), 0)
        .OnAxis(Count, 0)
        .OnAxis(Compound, 0)
        .OnAxis(RelevanceText(LogNote), 1)
        .OnAxis(Note, 1)
        .OnAxis(SearchText, 2)
        .OnAxis(Search, 2)
        .OnAxis(Count + " " + Search, 0)
        .OnAxis(ImageText, 7);

    private static (ToolFilterChatClient Client, FakeChatClient Inner) Build(
        FakeEmbeddingGenerator embeddings, TestLogCollector? logs = null, RequestKind? classified = null,
        Func<string, bool>? gated = null, bool filterHosted = false)
    {
        var inner = new FakeChatClient();
        inner.Say("ok");
        var client = new ToolFilterChatClient(
            inner,
            filterableNames: new HashSet<string>(["count_pending_orders", "log_order_note"], StringComparer.OrdinalIgnoreCase),
            embeddings: embeddings,
            minScore: 0.35f,
            maxTools: 12,
            logger: logs is null
                ? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance
                : new TestLoggerProvider(logs).CreateLogger("test"),
            filterHosted: filterHosted,
            isConfirmationGated: gated,
            isForcibleRead: name => name == "count_pending_orders",
            classify: classified is null ? null : (_, _, _) => Task.FromResult(classified));
        return (client, inner);
    }

    private static Task Send(ToolFilterChatClient client, string message, params AITool[] tools)
        => client.GetResponseAsync([new ChatMessage(ChatRole.User, message)], new ChatOptions { Tools = [.. tools] });

    [Fact]
    public async Task The_second_request_of_a_message_sends_the_action_it_asks_for()
    {
        var (client, inner) = Build(Geometry());

        await Send(client, Compound, CountPending, LogNote);

        inner.LastCall!.ToolNames.Should().Contain(["count_pending_orders", "log_order_note"],
            "each request of the message has its action");
    }

    [Fact]
    public async Task With_the_read_forced_first_the_rest_of_the_turn_still_has_the_action_of_the_second_request()
    {
        // The case as it was measured: RequireLookupForRecordQuestions classifies the message as a lookup, the first
        // request carries the reads, and from the second request on the turn's selection is replayed.
        var (client, inner) = Build(Geometry(), classified: RequestKind.Lookup);

        await Send(client, Compound, CountPending, LogNote);
        await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.User, Compound),
                new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "count_pending_orders")]),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", 12)]),
            ],
            new ChatOptions { Tools = [CountPending, LogNote] });

        inner.Calls.SelectMany(c => c.ToolNames).Should().Contain("log_order_note",
            "the note the second sentence asks for is declared in the turn");
        inner.LastCall!.ToolNames.Should().Contain("log_order_note", "the replay after the read carries it");
    }

    [Fact]
    public async Task A_message_of_one_sentence_is_scored_as_before_with_no_extra_embedding()
    {
        var embeddings = Geometry();
        var (client, inner) = Build(embeddings);

        await Send(client, Count, CountPending, LogNote);

        inner.LastCall!.ToolNames.Should().Contain("count_pending_orders").And.NotContain("log_order_note");
        embeddings.CallCount.Should().Be(2, "one call for the actions, one for the message");
    }

    [Fact]
    public async Task The_sentences_of_a_message_are_embedded_in_one_call()
    {
        var embeddings = Geometry();
        var (client, _) = Build(embeddings);

        await Send(client, Compound, CountPending, LogNote);

        embeddings.CallCount.Should().Be(3, "the actions, the whole message, and its sentences in one batch");
    }

    [Theory]
    [InlineData("How many orders are pending? Then log the note on order 1004.", 2)]
    [InlineData("Is the price of model 1.5 still valid in release v1.8.0 of the catalogue", 0)]
    [InlineData("Count the pending orders and log the note on order 1004", 0)]
    [InlineData("OK. Thanks! How many orders are pending today?", 0)]
    [InlineData("First sentence here. Second sentence here; third sentence here!\nFourth sentence here? Fifth sentence here.", 4)]
    public void A_message_is_split_at_punctuation_followed_by_a_space_or_at_a_line_break(string message, int expected)
    {
        ToolFilterChatClient.SentencesOf(message).Should().HaveCount(expected);
    }

    [Fact]
    public async Task An_action_that_needs_confirmation_selected_by_a_sentence_still_never_travels_alone()
    {
        const string Greeting = "Good morning, how are you?";
        const string Message = Greeting + " " + Note;
        var embeddings = Geometry().OnAxis(Greeting, 5).OnAxis(Message, 5);
        var (client, inner) = Build(embeddings, gated: name => name == "log_order_note");

        await Send(client, Message, CountPending, LogNote);

        inner.LastCall!.ToolNames.Should().Contain(["log_order_note", "count_pending_orders"],
            "BUG-099: the best-ranked action that needs no confirmation goes with it");
    }

    [Fact]
    public async Task If_the_sentences_cannot_be_embedded_the_whole_message_decides_with_a_warning()
    {
        var embeddings = Geometry();
        embeddings.ThrowWhenAsked = (Note, new HttpRequestException("rate limited"));
        var logs = new TestLogCollector();
        var (client, inner) = Build(embeddings, logs);

        await Send(client, Compound, CountPending, LogNote);

        inner.LastCall!.ToolNames.Should().Contain("count_pending_orders")
            .And.NotContain("log_order_note", "the selection of the whole message, as before");
        logs.ScopedRecords.Should().Contain(r => r.Level == LogLevel.Warning && r.Message.Contains("sentences"));
    }

    // #2298: the summary line names what was sent and the best action left out, with their scores, and never the message.

    [Fact]
    public async Task The_summary_line_names_the_actions_sent_and_the_best_left_out_with_their_scores()
    {
        var logs = new TestLogCollector();
        var (client, _) = Build(Geometry(), logs);

        await Send(client, Count, CountPending, LogNote);

        var line = logs.ScopedRecords.Should().ContainSingle(r => r.Level == LogLevel.Debug && r.Message.Contains("tools sent ("))
            .Subject.Message;
        line.Should().EndWith("minScore=0.35); matched: count_pending_orders 1.000; best left out: log_order_note 0.000.",
            "each action sent with its score, and the best-ranked that was not");
        line.Should().NotContain(Count).And.NotContain("pending?", "names and scores only, never the user's words");
    }

    [Fact]
    public async Task With_every_action_sent_the_summary_line_says_none_was_left_out_and_never_quotes_the_message()
    {
        var logs = new TestLogCollector();
        var (client, _) = Build(Geometry(), logs);

        await Send(client, Compound, CountPending, LogNote);

        logs.ScopedRecords.Should().ContainSingle(r => r.Level == LogLevel.Debug && r.Message.Contains("tools sent ("))
            .Subject.Message.Should()
            .EndWith("; matched: count_pending_orders 1.000, log_order_note 1.000; best left out: none.");
        logs.ScopedRecords.Should().NotContain(r => r.Message.Contains(Count) || r.Message.Contains(Note)
                                                    || r.Message.Contains("1004") || r.Message.Contains("reviewed"),
            "no line of the filter carries the user's words");
    }

    [Fact]
    public void The_selection_lists_the_actions_in_the_order_they_were_sent_and_names_one_without_a_score_bare()
    {
        var other = AIFunctionFactory.Create(() => 0, "unscored_action", "Not ranked");
        List<(AIFunction Tool, float Score)> ranked = [(LogNote, 0.512f), (CountPending, 0.4334f)];

        ToolFilterChatClient.Selection(ranked, [CountPending, other]).Should()
            .Be("matched: count_pending_orders 0.433, unscored_action; best left out: log_order_note 0.512");
        ToolFilterChatClient.Selection(ranked, []).Should().Be("matched: none; best left out: log_order_note 0.512");
        ToolFilterChatClient.Selection([], []).Should().Be("matched: none; best left out: none");
    }

    [Fact]
    public async Task A_sentence_that_asks_for_the_web_search_declares_it()
    {
        var (client, inner) = Build(Geometry(), filterHosted: true);

        await Send(client, Count + " " + Search, CountPending, new HostedWebSearchTool(), new HostedImageGenerationTool());

        inner.LastCall!.HostedToolNames.Should().Equal(nameof(HostedWebSearchTool));
    }
}
