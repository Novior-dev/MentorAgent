using FluentAssertions;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Extensions;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Novior.MentorAgent.Server.Hubs;
using Xunit;

namespace Novior.MentorAgent.Tests.Server;

/// <summary>
/// Story 1288 — on the hub, a UI action the client declared in its page snapshot goes through the gate like every
/// other action: the observers see its decisions, and an action a policy stops never reaches the client. The hub runs
/// a declared action by sending <c>UIActionRequested</c> to the client; before, it ran in the loop of
/// <c>UIActionsMiddleware</c>, which the gate never saw. The in-process path (Blazor Server, MAUI Hybrid) is
/// <c>UIActionGateTests</c>; <c>/mentor/chat</c> cannot declare UI actions — it has no page snapshot.
/// </summary>
public sealed class HubUIActionGateTests
{
    private sealed class Client
    {
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal List<(string Name, string? Parameter)> Requested { get; } = [];

        internal List<string> Navigated { get; } = [];

        internal void Attach(HubConnection hub)
        {
            hub.On("StreamingCompleted", () => _completed.TrySetResult());
            hub.On<string>("Error", _ => _completed.TrySetResult());
            hub.On<string, string?>("UIActionRequested", (name, parameter) =>
            {
                lock (Requested) Requested.Add((name, parameter));
            });
            hub.On<string>("NavigationRequested", url =>
            {
                lock (Navigated) Navigated.Add(url);
            });
        }

        internal Task WaitAsync() => _completed.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static async Task<(Client Client, HubConnection Hub)> DeclareAndAskAsync(ServerAppFactory app)
    {
        var hub = app.CreateHubConnection();
        var client = new Client();
        client.Attach(hub);
        await hub.StartAsync();

        await hub.InvokeAsync("UpdatePageContext", new PageContextSnapshot
        {
            PageName = "Orders",
            UIActions = [new UIActionInfo { Name = "select_order", Description = "Selects an order in the grid", ParameterHint = "integer: order id" }],
        });
        await hub.InvokeAsync("SendMessage", "seleziona l'ordine 1002", null);
        await client.WaitAsync();
        return (client, hub);
    }

    [Fact]
    public async Task A_UI_action_the_client_declared_goes_through_the_gate_and_reaches_the_client()
    {
        var observer = new RecordingActionObserver();
        await using var app = await ServerAppFactory.CreateAsync(configureServices: s => s.AddMentorActionObserver(observer));
        app.Chat.CallTool("select_order", new { parameter = 1002 }).Say("Selected.");

        var (client, hub) = await DeclareAndAskAsync(app);
        await using var _ = hub;
        await app.Services.GetRequiredService<MentorActionDecisions>().FlushAsync();

        client.Requested.Should().ContainSingle().Which.Name.Should().Be("select_order");
        observer.Steps("select_order").Should().Equal(["Allowed/allowed", "Executed/completed"],
            "an action of the page is decided by the gate on the hub too");
        observer.Seen.Should().Contain(d => d.ToolName == "select_order" && d.DisplayName == "Selects an order in the grid (parameter: integer: order id)",
            "the text of its decisions is its description, as the model reads it");
    }

    [Fact]
    public async Task A_UI_action_a_policy_stops_never_reaches_the_client()
    {
        var observer = new RecordingActionObserver();
        var policy = new TestActionPolicy
        {
            Verdict = r => r.ToolName == "select_order" ? MentorActionVerdict.Stop("not now") : MentorActionVerdict.Proceed,
        };
        await using var app = await ServerAppFactory.CreateAsync(configureServices: s =>
        {
            s.AddMentorActionObserver(observer);
            s.AddMentorActionPolicy(policy);
        });
        app.Chat.CallTool("select_order", new { parameter = 1002 }).Say("I could not.");

        var (client, hub) = await DeclareAndAskAsync(app);
        await using var _ = hub;
        await app.Services.GetRequiredService<MentorActionDecisions>().FlushAsync();

        client.Requested.Should().BeEmpty("the hub sends UIActionRequested only for an action the gate let through");
        observer.Steps("select_order").Should().ContainSingle().Which.Should().EndWith("/policy");
    }

    // -- BUG-276: on the hub, navigate_to takes back the actions of the page left ------------------------------------

    /// <summary>The client shows the orders page, at <paramref name="path"/> when it says one, with one UI action.</summary>
    private static async Task<(Client Client, HubConnection Hub)> AskOnOrdersAsync(ServerAppFactory app, string? path)
    {
        var hub = app.CreateHubConnection();
        var client = new Client();
        client.Attach(hub);
        await hub.StartAsync();

        await hub.InvokeAsync("UpdatePageContext", new PageContextSnapshot
        {
            PageName = "Orders",
            UIActions = [new UIActionInfo { Name = "select_order", Description = "Selects an order in the grid" }],
            Path = path,
        });
        await hub.InvokeAsync("SendMessage", "apri i prodotti", null);
        await client.WaitAsync();
        return (client, hub);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/orders")]
    [Trait("Rule", "page.left-not-offered")]
    public async Task On_the_hub_after_navigate_to_another_page_the_actions_of_the_page_left_are_not_offered(string? path)
    {
        // Up to 1.5.0 only a circuit took them back: the rest of a hub turn offered the actions of the page left, and
        // the model read executed an action the client then ignored.
        await using var app = await ServerAppFactory.CreateAsync();
        app.Chat.CallTool("navigate_to", new { url = "/reports" }).Say("Here are the reports.");

        var (_, hub) = await AskOnOrdersAsync(app, path);
        await using var _ = hub;

        app.Chat.Calls[0].ToolNames.Should().Contain("select_order");
        app.Chat.Calls[1].ToolNames.Should().NotContain("select_order",
            "the page shown after the navigation is the reports, path {0}", path ?? "(none)");
    }

    [Fact]
    [Trait("Rule", "page.left-not-offered")]
    public async Task On_the_hub_an_action_of_the_page_left_called_all_the_same_never_reaches_the_client()
    {
        var observer = new RecordingActionObserver();
        await using var app = await ServerAppFactory.CreateAsync(configureServices: s => s.AddMentorActionObserver(observer));
        app.Chat.CallTool("navigate_to", new { url = "/reports" }).CallTool("select_order", new { parameter = 1002 })
            .Say("I could not.");

        var (client, hub) = await AskOnOrdersAsync(app, path: null);
        await using var _ = hub;
        await app.Services.GetRequiredService<MentorActionDecisions>().FlushAsync();

        client.Requested.Should().BeEmpty("the action belongs to the page left");
        observer.Steps("select_order").Should().NotContain(s => s.StartsWith("Executed"),
            "nobody ran it: the model must not read it executed");
    }

    [Fact]
    [Trait("Rule", "page.left-not-offered")]
    public async Task On_the_hub_a_navigation_to_the_page_the_client_says_it_shows_keeps_its_actions()
    {
        await using var app = await ServerAppFactory.CreateAsync();
        app.Chat.CallTool("navigate_to", new { url = "/orders" }).Say("You are on the orders.");

        var (_, hub) = await AskOnOrdersAsync(app, "/orders/");
        await using var _ = hub;

        app.Chat.Calls[1].ToolNames.Should().Contain("select_order", "the client says it shows /orders already");
    }

    // -- BUG-277: an action's NavigateTo moves the hub client on a host with Razor components --------------------------

    /// <summary>A host with Razor components has a NavigationManager, which the hub's scope never initialises.</summary>
    private sealed class UninitialisedNavigationManager : NavigationManager;

    [Theory]
    [InlineData(null, true)]
    [InlineData("/products", true)]
    [InlineData("/orders", false)]
    public async Task On_a_host_with_Razor_components_an_actions_NavigateTo_moves_the_hub_client(string? path, bool moves)
    {
        // Up to 1.5.0 the gate read the NavigationManager's Uri, which threw: the action ran, and the client of an Auto or
        // a hosted WebAssembly app stayed where it was. navigate_to, which reads no Uri, moved it.
        await using var app = await ServerAppFactory.CreateAsync(
            configure: o => o.RequireConfirmationForWrites = false,
            configureServices: s => s.AddScoped<NavigationManager, UninitialisedNavigationManager>());
        app.Chat.CallTool("mark_order_reviewed", new { orderId = 7 }).Say("Done.");

        var (client, hub) = await AskOnOrdersAsync(app, path);
        await using var _ = hub;

        if (moves)
        {
            client.Navigated.Should().Equal(["/orders"], "mark_order_reviewed goes to /orders; the client says {0}", path ?? "(nothing)");
            app.Chat.Calls[1].ToolNames.Should().NotContain("select_order", "the page left offers none of its actions");
        }
        else
        {
            client.Navigated.Should().BeEmpty("the client says it shows /orders already");
            app.Chat.Calls[1].ToolNames.Should().Contain("select_order");
        }
    }

    // -- Story 1863: a client that answers its UI actions sends their outcome ----------------------------------------

    /// <summary>
    /// A client that answers (<see cref="PageContextSnapshot.AnswersUIActions"/>): to each <c>UIActionRun</c> it posts
    /// <paramref name="answer"/>'s query (<c>ok=true</c>, <c>ok=false&amp;error=…</c>), stops the turn when that is
    /// <c>"cancel"</c>, and does nothing when it is null.
    /// </summary>
    private static async Task<(Client Client, HubConnection Hub, List<string> Runs)> AnswerAsync(
        ServerAppFactory app, string? answer, TimeSpan? wait = null, List<Task<int>>? posts = null, bool asJson = false)
    {
        var hub = app.CreateHubConnection();
        var client = new Client();
        client.Attach(hub);
        var runs = new List<string>();
        hub.On<string, string, string?>("UIActionRun", (runId, name, parameter) =>
        {
            lock (runs) runs.Add($"{name}({parameter})");
            if (answer is null) return;
            var query = answer == "cancel"
                ? $"/mentor/cancel?connectionId={hub.ConnectionId}"
                : $"/mentor/ui-action-result?connectionId={hub.ConnectionId}&runId={runId}&{answer}";
            var post = PostTwiceAsync(app, query, again: posts is not null);
            if (posts is not null) lock (posts) posts.Add(post);
        });
        await hub.StartAsync();
        if (wait is { } w)
            app.Services.GetRequiredService<MentorHubScopes>().GetOrCreate(hub.ConnectionId!)
                .GetRequiredService<HubUIActionRunner>().Answer = w;

        // asJson: the page context as a client that is not .NET writes it, with the JSON names of the README.
        object context = asJson
            ? new Dictionary<string, object?>
            {
                ["pageName"] = "Orders",
                ["contextData"] = new Dictionary<string, object?>(),
                ["uiActions"] = new[] { new Dictionary<string, object?> { ["name"] = "select_order", ["description"] = "Selects an order in the grid" } },
                ["answersUIActions"] = true,
            }
            : new PageContextSnapshot
            {
                PageName = "Orders",
                UIActions = [new UIActionInfo { Name = "select_order", Description = "Selects an order in the grid" }],
                AnswersUIActions = true,
            };
        await hub.InvokeAsync("UpdatePageContext", context);
        await hub.InvokeAsync("SendMessage", "seleziona l'ordine 1002", null);
        await client.WaitAsync();
        return (client, hub, runs);
    }

    /// <summary>Posts the answer, and once more when <paramref name="again"/>: the status of the last post.</summary>
    private static async Task<int> PostTwiceAsync(ServerAppFactory app, string query, bool again)
    {
        var status = (int)(await app.Client.PostAsync(query, null)).StatusCode;
        return again ? (int)(await app.Client.PostAsync(query, null)).StatusCode * 1000 + status : status;
    }

    [Fact]
    [Trait("Rule", "page.gated")]
    public async Task A_UI_action_the_browser_ran_is_executed_once_the_client_says_so_and_its_run_is_answered_once()
    {
        var observer = new RecordingActionObserver();
        await using var app = await ServerAppFactory.CreateAsync(configureServices: s => s.AddMentorActionObserver(observer));
        app.Chat.CallTool("select_order", new { parameter = 1002 }).Say("Selected.");

        var posts = new List<Task<int>>();
        var (client, hub, runs) = await AnswerAsync(app, "ok=true", posts: posts);
        await using var _ = hub;
        await app.Services.GetRequiredService<MentorActionDecisions>().FlushAsync();

        runs.Should().Equal(["select_order(1002)"]);
        client.Requested.Should().BeEmpty("a client that answers gets UIActionRun, not UIActionRequested");
        observer.Steps("select_order").Should().Equal(["Allowed/allowed", "Executed/completed"]);
        (await Task.WhenAll(posts)).Should().Equal([404_200], "the first answer is taken, the same one again finds no run");
    }

    [Fact]
    [Trait("Rule", "page.gated")]
    public async Task A_client_that_is_not_dotnet_sets_answersUIActions_in_its_JSON_and_answers_its_UI_actions()
    {
        // The protocol of the README for a JavaScript client: the JSON name, not the .NET property.
        var observer = new RecordingActionObserver();
        await using var app = await ServerAppFactory.CreateAsync(configureServices: s => s.AddMentorActionObserver(observer));
        app.Chat.CallTool("select_order", new { parameter = 1002 }).Say("Selected.");

        var (client, hub, runs) = await AnswerAsync(app, "ok=true", asJson: true);
        await using var _ = hub;
        await app.Services.GetRequiredService<MentorActionDecisions>().FlushAsync();

        runs.Should().Equal(["select_order(1002)"]);
        client.Requested.Should().BeEmpty("answersUIActions in the JSON is enough to get UIActionRun");
        observer.Steps("select_order").Should().Equal(["Allowed/allowed", "Executed/completed"]);
    }

    [Fact]
    [Trait("Rule", "page.gated")]
    public async Task A_UI_action_that_threw_in_the_browser_failed_with_the_type_the_client_sent_and_never_its_message()
    {
        // Up to 1.6.0 the hub sent the action and the gate read it executed: the observers saw an action done that the
        // browser had failed, and the model told the user it was done.
        var observer = new RecordingActionObserver();
        await using var app = await ServerAppFactory.CreateAsync(configureServices: s => s.AddMentorActionObserver(observer));
        app.Chat.CallTool("select_order", new { parameter = 1002 }).Say("I could not.");

        var (_, hub, _) = await AnswerAsync(app, "ok=false&error=System.InvalidOperationException");
        await using var _hub = hub;
        await app.Services.GetRequiredService<MentorActionDecisions>().FlushAsync();

        observer.Steps("select_order").Should().Equal(["Allowed/allowed", "Failed/exception"]);
        observer.Seen.Single(d => d.Outcome == MentorActionOutcome.Failed).ExceptionType
            .Should().Be("System.InvalidOperationException");
        app.Chat.Calls[1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result?.ToString()
            .Should().Contain("failed in the browser",
            "the model reads that the action failed, not that it was done");
    }

    [Fact]
    [Trait("Rule", "page.gated")]
    public async Task A_UI_action_the_browser_never_answers_fails_with_a_timeout_and_the_turn_goes_on()
    {
        var observer = new RecordingActionObserver();
        await using var app = await ServerAppFactory.CreateAsync(configureServices: s => s.AddMentorActionObserver(observer));
        app.Chat.CallTool("select_order", new { parameter = 1002 }).Say("No answer.");

        var (_, hub, runs) = await AnswerAsync(app, answer: null, wait: TimeSpan.FromSeconds(1));
        await using var _ = hub;
        await app.Services.GetRequiredService<MentorActionDecisions>().FlushAsync();

        runs.Should().ContainSingle();
        observer.Steps("select_order").Should().Equal(["Allowed/allowed", "Failed/exception"],
            "a timeout is a failure with a reason code, never an outcome of its own");
        observer.Seen.Single(d => d.Outcome == MentorActionOutcome.Failed).ExceptionType.Should().Be(typeof(TimeoutException).FullName);
        app.Services.GetRequiredService<MentorHubScopes>().GetOrCreate(hub.ConnectionId!)
            .GetRequiredService<HubUIActionRunner>().Waiting.Should().BeEmpty();
    }

    [Fact]
    [Trait("Rule", "page.gated")]
    public async Task Stop_while_the_browser_has_not_answered_stops_the_UI_action()
    {
        var observer = new RecordingActionObserver();
        await using var app = await ServerAppFactory.CreateAsync(configureServices: s => s.AddMentorActionObserver(observer));
        app.Chat.CallTool("select_order", new { parameter = 1002 }).Say("Stopped.");

        var (_, hub, _) = await AnswerAsync(app, "cancel");
        await using var _hub = hub;
        await app.Services.GetRequiredService<MentorActionDecisions>().FlushAsync();

        observer.Steps("select_order").Should().Equal(["Allowed/allowed", "Stopped/stop"],
            "the wait ends with the turn, before the 30 seconds, and the action is the user's stop");
    }

    [Fact]
    [Trait("Rule", "page.gated")]
    public async Task A_UI_actions_answer_comes_from_its_connections_owner_and_carries_a_type_and_nothing_else()
    {
        await using var app = await ServerAppFactory.CreateAsync();
        await using var anna = app.CreateHubConnectionAs("anna");
        await anna.StartAsync();
        await anna.InvokeAsync("UpdatePageContext", new PageContextSnapshot());   // the scope is there once a call went through
        var id = anna.ConnectionId!;

        async Task<int> Post(string query, string user)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/mentor/ui-action-result?{query}");
            request.Headers.Add(ServerAppFactory.AsUserHeader, user);
            return (int)(await app.Client.SendAsync(request)).StatusCode;
        }

        var run = Guid.NewGuid();
        (await Post($"connectionId={id}&runId={run}&ok=true", "anna")).Should().Be(404, "no run of hers waits");
        (await Post($"connectionId={id}&runId={run}&ok=true", "bruno")).Should().Be(403, "not his connection");
        (await Post($"connectionId={id}&runId={run}&ok=true", "-")).Should().Be(401);
        (await Post($"connectionId=gone&runId={run}&ok=true", "anna")).Should().Be(404);
        (await Post($"connectionId={id}&runId={run}&ok=false", "anna")).Should().Be(400, "a failure says its type");
        (await Post($"connectionId={id}&runId={run}&ok=false&error=Anna%20Rossi%2C%20Via%20Roma%201", "anna")).Should().Be(400,
            "the type reaches the observers: an identifier, never a text of the page");
        (await Post($"connectionId={id}&runId={run}&ok=false&error={new string('A', 129)}", "anna")).Should().Be(400);
        (await Post($"connectionId={id}&runId={run}&ok=true&error=System.Exception", "anna")).Should().Be(400);
    }
}
