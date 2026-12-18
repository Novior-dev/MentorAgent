using FluentAssertions;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Tests.App;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.Extensions.AI;
using Xunit;

namespace Novior.MentorAgent.Tests.Levels;

/// <summary>
/// BUG-306 — a message that asks for two things, one a specialist's and one the coordinator's own action.
///
/// <para>
/// Found live on the 1.8.0 branch: "show me the pending orders, then log a note on the first one" logged the note in
/// none of twelve runs. The filter had chosen the note action (cosine 0.650, first of fourteen) and the turn's later
/// requests carried it; but the record question forced a first call among the reads and the ways out, the model took
/// <c>route_to_specialist</c> with the whole message, the specialist answered the list and said "here I cannot log
/// notes" — the note is an action of the coordinator — and the coordinator relayed that.
/// </para>
///
/// <para>
/// The fake below is one brain answering as whoever is asking, told apart by the tools it is handed, as in
/// <see cref="RepeatedDelegationTests"/>. As the coordinator it does what the delegation's result tells it and
/// nothing more: it hands on the whole message, and after the specialist's answer it calls its own action only if
/// the result says to. What a real model does with the same words is measured live.
/// </para>
/// </summary>
public sealed class CompoundDelegationTests
{
    private const int Relevant = 0;
    private const int Unrelated = 1;

    private const string Message = "Where is order 7? Then export the order ledger.";

    private const string SpecialistAnswer =
        "Order 7 is in transit. I cannot export the order ledger: that is not something I can do here.";

    private static readonly string[] ToolTexts =
    [
        "cancel_order: Cancels an existing order",
        "issue_refund: Issues a refund",
        "export_ledger: Exports the order ledger",
        "count_open_orders: Counts open orders",
        "show_order_card: Shows an order as a card",
        "get_weather: Returns the weather for a city",
        "get_active_orders: Returns the list of active orders",
        "failing_action: Always fails, for exception mapping",
        "mark_order_reviewed: Marks an order as reviewed",
        "get_policy_for_category: Returns the reimbursement policy for a category",
        "submit_expense_report: Submits a new expense report",
    ];

    private sealed class Trace
    {
        public List<string> Events { get; } = [];
        public List<IReadOnlyList<string>> CoordinatorTools { get; } = [];
        public List<ChatToolMode?> CoordinatorModes { get; } = [];
        public string? Received;
        public override string ToString() => string.Join(Environment.NewLine, Events);
    }

    /// <summary>
    /// The whole host of the live case: semantic filtering, the forced read for record questions, the function
    /// invocation and its gates. The user holds the role <c>export_ledger</c> asks for, which runs without a
    /// confirmation, so what this test sees is the coordinator's choice and not a dialog.
    /// </summary>
    private static MentorHostFixture Host()
    {
        var host = MentorHostFixture.Create(o =>
        {
            o.EnableToolFiltering = true;
            o.ToolFilterMinScore = 0.35f;
            o.MemoryAutoCapture = false;
            o.RequireLookupForRecordQuestions = true;
            o.IsReadOnlyAction = name => name is "count_open_orders" or "get_active_orders";
        }, withEmbeddings: true);
        host.Auth.SignIn("ada", "Manager", "Admin");

        // The live geometry: the coordinator's action is the message's best match, a read clears the line too.
        var emb = host.Embeddings!;
        emb.OnAxis(Message, Relevant)
           .OnAxis("Where is order 7?", Relevant)
           .OnAxis("Then export the order ledger.", Relevant);
        foreach (var t in ToolTexts) emb.OnAxis(t, Unrelated);
        emb.AtSimilarity("export_ledger: Exports the order ledger", Relevant, 0.65f)
           .AtSimilarity("count_open_orders: Counts open orders", Relevant, 0.40f);
        return host;
    }

    private static Trace Script(FakeChatClient chat)
    {
        var trace = new Trace();
        chat.Respond(Brain);
        return trace;

        ChatResponse Brain(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
        {
            var tools = options?.Tools?.Select(t => t.Name).ToList() ?? [];

            if (tools.Count == 0)
            {
                var asked = (options?.Instructions ?? string.Empty) + string.Join("\n", messages.Select(m => m.Text));
                return Text(asked.Contains("You classify one message", StringComparison.Ordinal) ? "LOOKUP" : "SAFE");
            }

            if (tools.Contains("route_to_specialist") || tools.Contains("navigate_to"))
            {
                trace.CoordinatorTools.Add(tools);
                trace.CoordinatorModes.Add(options?.ToolMode);

                var result = messages.LastOrDefault()?.Contents.OfType<FunctionResultContent>().LastOrDefault();
                if (result is null)
                {
                    trace.Events.Add("coordinator hands on the whole message");
                    return Call("route_to_specialist", new Dictionary<string, object?> { ["request"] = Message });
                }

                var called = messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
                    .FirstOrDefault(c => c.CallId == result.CallId)?.Name;
                if (called == "route_to_specialist")
                {
                    trace.Received = result.Result?.ToString() ?? string.Empty;
                    trace.Events.Add("coordinator received: " + trace.Received);

                    // Does what the result says: no more.
                    if (trace.Received.Contains("do it now", StringComparison.Ordinal) && tools.Contains("export_ledger"))
                    {
                        trace.Events.Add("coordinator calls its own export_ledger");
                        return Call("export_ledger", new Dictionary<string, object?>());
                    }

                    trace.Events.Add("coordinator relays the specialist's answer");
                    return Text(trace.Received);
                }

                trace.Events.Add($"coordinator received the result of {called}");
                return Text("Order 7 is in transit, and the order ledger is exported.");
            }

            var handoffs = tools.Where(t => t.StartsWith("handoff_to", StringComparison.Ordinal)).ToList();
            if (handoffs.Count > 0 && handoffs.Count == tools.Count)
            {
                trace.Events.Add("triage hands off via " + handoffs[0]);
                return Call(handoffs[0], new Dictionary<string, object?>());
            }

            trace.Events.Add("specialist answers its half");
            return Text(SpecialistAnswer);
        }

        ChatResponse Text(string text) => new(new ChatMessage(ChatRole.Assistant, text))
        {
            ModelId = chat.ModelId,
            Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 },
        };

        ChatResponse Call(string name, IDictionary<string, object?> args) =>
            new(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent(Guid.NewGuid().ToString("N"), name, args)]))
            {
                ModelId = chat.ModelId,
                Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 },
            };
    }

    [Fact]
    public async Task A_compound_message_handed_on_whole_still_gets_the_coordinators_own_action_done()
    {
        await using var host = Host();
        var trace = Script(host.Chat!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var error = await host.RunTurnAsync(Message, deadline.Token);

        error.Should().BeNull();

        // The live shape first: if one of these fails, the fake or the host is wrong, not the fix.
        trace.CoordinatorModes.Should().NotBeEmpty("the coordinator has to have been asked. Trace:{0}{1}",
            Environment.NewLine, trace);
        trace.CoordinatorModes[0].Should().Be(ChatToolMode.RequireAny, "a record question forces the first call");
        trace.CoordinatorTools[0].Should().Contain("route_to_specialist", "the specialist is one of the ways out");
        trace.CoordinatorTools[0].Should().NotContain("export_ledger", "the forced call is a read or a way out");
        trace.CoordinatorTools.Should().HaveCountGreaterThan(1);
        trace.CoordinatorTools[1].Should().Contain("export_ledger",
            "after the forced call the turn has its whole selection, the coordinator's action with it");
        trace.Received.Should().Contain("Order 7 is in transit.", "the specialist's words still travel");

        host.Get<TestOrderService>().Invoked.Should().Contain(nameof(TestOrderService.ExportLedger),
            "the specialist's \"I cannot\" is about its own tools: the coordinator has the action, and the result " +
            "of the delegation has to say so. Trace:{0}{1}", Environment.NewLine, trace);
    }

    [Fact]
    public async Task The_coordinator_is_told_to_hand_on_only_the_specialists_part()
    {
        await using var host = Host();
        Script(host.Chat!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await host.RunTurnAsync(Message, deadline.Token);

        var route = host.Chat!.Calls
            .SelectMany(c => c.Tools)
            .FirstOrDefault(t => t.Name == "route_to_specialist");
        route.Should().NotBeNull("the coordinator has to have been offered the specialist");

        var request = route!.JsonSchema.GetProperty("properties").GetProperty("request");
        request.GetProperty("description").GetString().Should().Be(MentorOrchestrator.OwnPartOfTheRequest);
        MentorOrchestrator.OwnPartOfTheRequest.Should().Contain("Only the part of the user's request")
            .And.Contain("do that part yourself");
    }
}
