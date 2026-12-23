using System.Text.RegularExpressions;
using FluentAssertions;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Middleware;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.Extensions.AI;
using Xunit;

namespace Novior.MentorAgent.Tests.Filtering;

/// <summary>
/// BUG-306 — asked over A2A to count the pending orders and then to add a note to one of them, the coordinator had the
/// note's action and still answered that it could not add notes: zero times in twelve. With the notice of an action
/// left out turned off, two times in three; the rest came from the forced read, whose first request declares the reads
/// alone, so the model planned the turn without the note's action. Two changes, tested here:
/// <list type="bullet">
/// <item>The notice says first that every part of a message one of the tools does is the model's to do, also after a
/// read or a delegation, and its refusal is for the part none of them does, without capitals that push to refuse. It
/// still names no action left out (BUG-200) and keeps the rule against an invented "done" and its follow-up (BUG-224).</item>
/// <item>A forced read's request names the application's tools, not declared reads, that the rest of the turn declares,
/// and says to call one of them only for what the user asked for — a question that only reads is not a reason to write.</item>
/// </list>
/// </summary>
public sealed class ToolsAfterReadTests
{
    private const string Question = "How many orders are open?";

    private static readonly string[] Reads = ["count_open_orders", "get_active_orders", "show_order_card"];

    private const string EnglishStart = "This first request gives you only some of your tools, to read the records first.";
    private const string EnglishOnlyAsked = "never call one of them for something the user did not ask for.";
    private const string ItalianStart = "Questa prima richiesta ti dà solo una parte dei tuoi strumenti, per leggere prima i dati.";
    private const string ItalianOnlyAsked = "non chiamarne mai uno per una cosa che l'utente non ha chiesto.";

    /// <summary>The option on, no tool filtering; the user holds <paramref name="roles"/>.</summary>
    private static MentorHostFixture Host(Action<MentorOptions>? configure = null, params string[] roles)
    {
        var host = MentorHostFixture.Create(o =>
        {
            o.RequireLookupForRecordQuestions = true;
            o.IsReadOnlyAction = name => Reads.Contains(name);
            o.MemoryAutoCapture = false;
            configure?.Invoke(o);
        });
        host.Auth.SignIn("ada", roles);
        return host;
    }

    private static IReadOnlyList<FakeChatClient.RecordedCall> CoordinatorCalls(MentorHostFixture host)
        => host.Chat!.Calls.Where(c => c.ToolNames.Count > 0).ToList();

    /// <summary>The tools the sentence names, or null when the request has no sentence.</summary>
    private static string[]? Named(FakeChatClient.RecordedCall call, string start = EnglishStart)
    {
        var instructions = call.Instructions ?? "";
        var at = instructions.IndexOf(start, StringComparison.Ordinal);
        if (at < 0) return null;
        var list = Regex.Match(instructions[at..], @":\s*(?<names>[a-z_]+(?:, [a-z_]+)*)\.").Groups["names"].Value;
        return list.Split(", ", StringSplitOptions.RemoveEmptyEntries);
    }

    private static string OneLine(string text) => Regex.Replace(text, @"\s+", " ");

    // ── The forced read's request ───────────────────────────────────────────────

    [Fact]
    public async Task A_forced_read_names_the_actions_the_rest_of_the_turn_declares_and_says_to_call_one_only_for_what_was_asked()
    {
        await using var host = Host(roles: ["Manager", "Admin"]);
        host.Chat!.Say("LOOKUP").CallTool("count_open_orders").Say("There are 3.");

        await host.RunTurnAsync(Question);

        var calls = CoordinatorCalls(host);
        calls[0].ToolMode.Should().Be(ChatToolMode.RequireAny);
        var named = Named(calls[0]);
        named.Should().NotBeNull("the first request declares the reads alone, and the model is told what comes after them");
        named.Should().Contain(["cancel_order", "issue_refund", "export_ledger"]);
        named.Should().NotContain(Reads, "a declared read is not what the sentence is for");
        named.Should().NotContain(["route_to_specialist", "navigate_to"], "only the application's own tools");
        named.Should().OnlyContain(n => calls[1].ToolNames.Contains(n), "every tool named is declared by the next request");
        (calls[0].Instructions ?? "").Should().Contain(EnglishOnlyAsked,
            "a question that only reads is no reason to call an action that writes");
    }

    [Fact]
    public async Task The_requests_after_the_read_do_not_repeat_the_sentence()
    {
        await using var host = Host(roles: ["Manager", "Admin"]);
        host.Chat!.Say("LOOKUP").CallTool("count_open_orders").Say("There are 3.");

        await host.RunTurnAsync(Question);

        var calls = CoordinatorCalls(host);
        calls.Should().HaveCountGreaterThan(1);
        calls.Skip(1).Should().OnlyContain(c => !(c.Instructions ?? "").Contains(EnglishStart),
            "the tools are back: there is nothing to announce");
    }

    [Fact]
    public async Task A_forced_read_never_names_an_action_left_out_for_the_users_roles()
    {
        // BUG-200: the model was offered, and told about, actions the user had no role for.
        await using var host = Host();
        host.Chat!.Say("LOOKUP").CallTool("count_open_orders").Say("There are 3.");

        await host.RunTurnAsync(Question);

        var calls = CoordinatorCalls(host);
        var named = Named(calls[0]);
        named.Should().NotBeNull();
        named.Should().Contain("issue_refund", "it needs no role");
        named.Should().NotContain(["cancel_order", "export_ledger"], "ada holds neither role");
        calls.Should().OnlyContain(c => !(c.Instructions ?? "").Contains("export_ledger"), "no request names it");
    }

    [Fact]
    public async Task A_message_that_is_not_forced_has_no_sentence()
    {
        await using var host = Host(roles: ["Manager", "Admin"]);
        host.Chat!.Say("OTHER").Say("Hello!");

        await host.RunTurnAsync("Hello");

        CoordinatorCalls(host).Should().OnlyContain(c => !(c.Instructions ?? "").Contains(EnglishStart));
    }

    [Fact]
    public async Task In_italian_the_sentence_is_in_italian()
    {
        await using var host = Host(o => o.Language = MentorLanguage.Italian, "Manager", "Admin");
        host.Chat!.Say("LOOKUP").CallTool("count_open_orders").Say("Sono 3.");

        await host.RunTurnAsync("Quanti ordini sono aperti?");

        var first = CoordinatorCalls(host)[0];
        Named(first, ItalianStart).Should().Contain("cancel_order");
        (first.Instructions ?? "").Should().Contain(ItalianOnlyAsked).And.NotContain(EnglishStart);
    }

    [Fact]
    public async Task On_Anthropic_the_sentence_comes_before_the_call_that_is_asked_for()
    {
        await using var host = Host(roles: ["Manager", "Admin"]);
        host.Chat!.ProviderName = "anthropic";
        host.Chat.Say("LOOKUP").CallTool("count_open_orders").Say("There are 3.");

        await host.RunTurnAsync(Question);

        var instructions = CoordinatorCalls(host)[0].Instructions ?? "";
        var sentence = instructions.IndexOf(EnglishStart, StringComparison.Ordinal);
        sentence.Should().BeGreaterThanOrEqualTo(0);
        sentence.Should().BeLessThan(instructions.IndexOf("Your first step now is a call", StringComparison.Ordinal),
            "the call asked for stays the last thing the request says");
    }

    [Fact]
    public async Task With_tool_filtering_the_sentence_names_the_actions_of_the_turns_selection_only()
    {
        // The BUG-306 shape: one message, a count and an action on the records.
        const string query = "Count the open orders and mark order 5 as reviewed";
        await using var host = MentorHostFixture.Create(o =>
        {
            o.EnableToolFiltering = true;
            o.ToolFilterMinScore = 0.35f;
            o.RequireLookupForRecordQuestions = true;
            o.IsReadOnlyAction = name => Reads.Contains(name);
            o.MemoryAutoCapture = false;
        }, withEmbeddings: true);
        host.Auth.SignIn("ada", "Manager", "Admin");
        var emb = host.Embeddings!;
        emb.OnAxis(query, 0);
        foreach (var t in new[]
                 {
                     "cancel_order: Cancels an existing order", "issue_refund: Issues a refund",
                     "export_ledger: Exports the order ledger", "count_open_orders: Counts open orders",
                     "show_order_card: Shows an order as a card", "get_active_orders: Returns the list of active orders",
                     "failing_action: Always fails, for exception mapping", "mark_order_reviewed: Marks an order as reviewed",
                     "get_weather: Returns the weather for a city",
                 })
            emb.OnAxis(t, 1);
        emb.AtSimilarity("count_open_orders: Counts open orders", 0, 0.68f)
           .AtSimilarity("mark_order_reviewed: Marks an order as reviewed", 0, 0.61f);
        host.Chat!.Say("LOOKUP").CallTool("count_open_orders").Say("There are 3.");

        await host.RunTurnAsync(query);

        var calls = CoordinatorCalls(host);
        calls[0].ToolMode.Should().Be(ChatToolMode.RequireAny);
        calls[0].ToolNames.Should().NotContain("mark_order_reviewed", "the first request declares the reads alone");
        var named = Named(calls[0]);
        named.Should().Contain("mark_order_reviewed", "the message selected it, and the next request declares it");
        named.Should().NotContain(["issue_refund", "export_ledger", "cancel_order"], "the message did not select them");
        named.Should().OnlyContain(n => calls[1].ToolNames.Contains(n));
    }

    [Fact]
    public async Task A_declared_read_the_first_request_leaves_for_later_is_not_named()
    {
        // Four reads selected, three forced (GatedCompanions): the fourth comes after the read, and is still a read.
        const string query = "Count the open orders and mark order 5 as reviewed";
        await using var host = MentorHostFixture.Create(o =>
        {
            o.EnableToolFiltering = true;
            o.ToolFilterMinScore = 0.35f;
            o.RequireLookupForRecordQuestions = true;
            o.IsReadOnlyAction = name => Reads.Contains(name) || name == "get_weather";
            o.MemoryAutoCapture = false;
        }, withEmbeddings: true);
        host.Auth.SignIn("ada", "Manager", "Admin");
        var emb = host.Embeddings!;
        emb.OnAxis(query, 0);
        foreach (var t in new[]
                 {
                     "cancel_order: Cancels an existing order", "issue_refund: Issues a refund",
                     "export_ledger: Exports the order ledger", "count_open_orders: Counts open orders",
                     "show_order_card: Shows an order as a card", "get_active_orders: Returns the list of active orders",
                     "failing_action: Always fails, for exception mapping", "mark_order_reviewed: Marks an order as reviewed",
                     "get_weather: Returns the weather for a city",
                 })
            emb.OnAxis(t, 1);
        emb.AtSimilarity("count_open_orders: Counts open orders", 0, 0.70f)
           .AtSimilarity("get_active_orders: Returns the list of active orders", 0, 0.66f)
           .AtSimilarity("show_order_card: Shows an order as a card", 0, 0.64f)
           .AtSimilarity("mark_order_reviewed: Marks an order as reviewed", 0, 0.61f)
           .AtSimilarity("get_weather: Returns the weather for a city", 0, 0.50f);
        host.Chat!.Say("LOOKUP").CallTool("count_open_orders").Say("There are 3.");

        await host.RunTurnAsync(query);

        var calls = CoordinatorCalls(host);
        calls[0].ToolNames.Should().NotContain("get_weather", "three reads are forced, and it ranked fourth");
        calls[1].ToolNames.Should().Contain("get_weather", "the rest of the turn declares it");
        var named = Named(calls[0]);
        named.Should().Contain("mark_order_reviewed");
        named.Should().NotContain("get_weather", "a declared read is not what the sentence is for");
    }

    // ── The notice of an action left out ────────────────────────────────────────

    /// <summary>Each language's sentence about a message that asks for more than one thing, and the capitals it lost.</summary>
    public static TheoryData<MentorLanguage, string, string[]> Parts => new()
    {
        { MentorLanguage.English, "When a message asks for more than one thing, do yourself every part", ["NOT available", "ONE short"] },
        { MentorLanguage.Italian, "Quando un messaggio chiede più cose, fai tu ogni parte", ["NON sono", "UNA sola"] },
        { MentorLanguage.French, "Quand un message demande plusieurs choses, fais toi-même chaque partie", ["PAS disponibles", "UNE seule"] },
        { MentorLanguage.German, "Wenn eine Nachricht um mehrere Dinge bittet, erledige selbst jeden Teil", ["NICHT zur", "EINEM kurzen"] },
        { MentorLanguage.Spanish, "Cuando un mensaje pida varias cosas, haz tú cada parte", ["NO están", "UNA sola"] },
        { MentorLanguage.Portuguese, "Quando uma mensagem pedir várias coisas, faça você mesmo cada parte", ["NÃO estão", "UMA única"] },
        { MentorLanguage.Dutch, "Als een bericht om meerdere dingen vraagt, doe dan zelf elk deel", ["NIET beschikbaar", "ÉÉN korte"] },
        { MentorLanguage.Polish, "Gdy wiadomość prosi o kilka rzeczy, sam wykonaj każdą część", ["NIE są", "JEDNYM krótkim"] },
        { MentorLanguage.Japanese, "メッセージが複数のことを求めている場合は", ["短い文を一つだけ返してください"] },
        { MentorLanguage.Chinese, "当一条消息要求多件事时", ["只有当用户要求的事情"] },
    };

    /// <summary>BUG-312 — each language's sentence that another action does not take the place of the one asked for.</summary>
    public static TheoryData<MentorLanguage, string> NoSubstitute => new()
    {
        { MentorLanguage.English, "An action that does something else does not replace the one asked for" },
        { MentorLanguage.Italian, "Un'azione che fa un'altra cosa non sostituisce quella chiesta" },
        { MentorLanguage.French, "Une action qui fait autre chose ne remplace pas celle qui est demandée" },
        { MentorLanguage.German, "Eine Aktion, die etwas anderes tut, ersetzt nicht die erbetene" },
        { MentorLanguage.Spanish, "Una acción que hace otra cosa no sustituye a la que se pide" },
        { MentorLanguage.Portuguese, "Uma ação que faz outra coisa não substitui a que foi pedida" },
        { MentorLanguage.Dutch, "Een actie die iets anders doet, vervangt niet de actie waarom gevraagd wordt" },
        { MentorLanguage.Polish, "Akcja, która robi coś innego, nie zastępuje tej, o którą proszono" },
        { MentorLanguage.Japanese, "別のことをする操作は、求められた操作の代わりにはなりません" },
        { MentorLanguage.Chinese, "做其他事情的操作不能代替所要求的操作" },
    };

    [Theory]
    [MemberData(nameof(NoSubstitute))]
    public void In_every_language_the_notice_says_another_action_does_not_take_the_place_of_the_one_asked_for(
        MentorLanguage language, string sentence)
    {
        var texts = MentorPromptTexts.For(language);
        var notice = OneLine(RoleFilterChatClient.Notice(signInMayHelp: false, language));
        var parts = Parts.Single(row => (MentorLanguage)row[0] == language)[1].ToString()!;

        notice.Should().Contain(sentence);
        notice.IndexOf(sentence, StringComparison.Ordinal).Should().BeGreaterThan(notice.IndexOf(parts, StringComparison.Ordinal),
            "{0}: after the rule about the parts a tool does", language);
        notice.Should().EndWith(OneLine(texts.NotAvailableFollowUp).TrimEnd(), "{0}: BUG-224's follow-up still closes it", language);
    }

    [Theory]
    [MemberData(nameof(Parts))]
    public void In_every_language_the_notice_says_to_do_every_part_a_tool_does_and_keeps_the_rules_against_an_invented_result(
        MentorLanguage language, string parts, string[] gone)
    {
        var texts = MentorPromptTexts.For(language);
        var notice = OneLine(RoleFilterChatClient.Notice(signInMayHelp: false, language));

        notice.Should().Contain(parts);
        notice.Should().NotContainAny(gone, "{0}: the capitals that pushed the model to refuse are gone", language);
        notice.Should().EndWith(OneLine(texts.NotAvailableFollowUp).TrimEnd(), "{0}: BUG-224's follow-up closes it", language);
        texts.ToolsAfterRead.Should().Contain("{tools}", "{0}", language);
    }

    [Fact]
    public async Task In_italian_the_notice_of_a_turn_that_leaves_an_action_out_says_to_do_every_part_a_tool_does()
    {
        await using var host = MentorHostFixture.Create(o =>
        {
            o.Language = MentorLanguage.Italian;
            o.MemoryAutoCapture = false;
        });
        host.Auth.SignIn("ada", "Manager");
        host.Chat!.Say("Qui non posso.");

        (await host.RunTurnAsync("esporta il registro")).Should().BeNull();

        var all = CoordinatorCalls(host).Single().Instructions ?? "";
        var instructions = OneLine(all[Math.Max(0, all.LastIndexOf("## ", StringComparison.Ordinal))..]);
        instructions.Should().Contain("Quando un messaggio chiede più cose, fai tu ogni parte che uno dei tuoi strumenti fa")
            .And.Contain("Solo per una parte della richiesta che nessuno dei tuoi strumenti può fare")
            .And.Contain("NON scrivere MAI che un'azione è stata eseguita")
            .And.NotContain("export_ledger", "the notice names no action left out (BUG-200)");
    }
}
