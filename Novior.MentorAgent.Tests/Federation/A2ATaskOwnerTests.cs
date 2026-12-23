using System.Net;
using System.Security.Claims;
using System.Text.Json;
using A2A;
using FluentAssertions;
using FluentAssertions.Execution;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Extensions;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Novior.MentorAgent.Tests.Federation;

/// <summary>
/// BUG-322 — a task belongs to the caller that started it. The A2A SDK keeps every task of the process in one store and
/// asks nobody who is calling, and MentorAgent did not either: any caller of <c>/a2a</c> listed everybody's tasks, with
/// the replies in them, read one by its id, followed it and stopped it.
///
/// <para>
/// Another caller is answered exactly as for a task that does not exist: a different code, or another word, would tell
/// him that it does.
/// </para>
/// </summary>
public sealed class A2ATaskOwnerTests
{
    private const string Secret = "The Rossi order is worth 4,210 euros.";
    private const string Alice = "alice", Bob = "bob", Anonymous = "-";

    /// <summary>Authentication before the endpoint, as in a host that protects <c>/a2a</c>; who calls is each client's header.</summary>
    private static Task<ServerAppFactory> HostAsync(Action<IServiceCollection>? services = null)
        => ServerAppFactory.CreateAsync(
            configure: o =>
            {
                o.A2AServerEnabled = true;
                o.A2AServerUrl = "http://localhost/a2a";
                o.MemoryAutoCapture = false;
            },
            configureServices: services,
            configureApp: a =>
            {
                a.UseAuthentication();
                a.UseEndpoints(e => e.MapMentorAgentA2A());
            });

    private static A2AClient ClientOf(ServerAppFactory app, string caller)
    {
        var http = app.Client;
        http.DefaultRequestHeaders.Add(ServerAppFactory.AsUserHeader, caller);
        return new A2AClient(new Uri("http://localhost/a2a"), http);
    }

    private static SendMessageRequest Request(string text, string? taskId = null, string? contextId = null, bool returnImmediately = false) => new()
    {
        Message = new Message
        {
            Role      = Role.User,
            MessageId = Guid.NewGuid().ToString("N"),
            TaskId    = taskId,
            ContextId = contextId,
            Parts     = [Part.FromText(text)],
        },
        Configuration = returnImmediately ? new SendMessageConfiguration { ReturnImmediately = true } : null,
    };

    /// <summary>A finished task of <paramref name="client"/>'s caller, whose reply is <paramref name="reply"/>.</summary>
    private static async Task<AgentTask> FinishedAsync(ServerAppFactory app, A2AClient client, string text, string reply, CancellationToken ct)
    {
        app.Chat.CallTool("count_open_orders").Say(reply);
        var task = (await client.SendMessageAsync(Request(text), ct)).Task;
        task.Should().NotBeNull();
        task!.Status.State.Should().Be(TaskState.Completed);
        return task;
    }

    private static async Task<TaskState> EndedAsync(A2AClient client, string taskId, CancellationToken ct)
    {
        while (true)
        {
            var state = (await client.GetTaskAsync(new GetTaskRequest { Id = taskId }, ct)).Status.State;
            if (state is TaskState.Completed or TaskState.Failed or TaskState.Canceled or TaskState.Rejected) return state;
            await Task.Delay(20, ct);
        }
    }

    private static async Task DrainAsync(IAsyncEnumerable<StreamResponse> events)
    {
        await foreach (var _ in events) { }
    }

    /// <summary>What the caller is told, with the task's id taken out: the same text for two ids is the same answer.</summary>
    private static async Task<string> AnswerAsync(Func<string, Task> ask, string taskId)
    {
        try
        {
            await ask(taskId);
            return "answered";
        }
        catch (A2AException ex)
        {
            return $"{ex.ErrorCode}: {ex.Message.Replace(taskId, "<id>", StringComparison.Ordinal)}";
        }
    }

    [Theory]
    [InlineData(Bob, false)]
    [InlineData(Anonymous, false)]
    [InlineData(Bob, true)]   // a host that turned push notifications on: a webhook on a finished task is sent all of it
    public async Task Another_callers_task_is_answered_as_one_that_does_not_exist(string other, bool pushNotifications)
    {
        var sender = Substitute.For<IPushNotificationSender>();
        var urls = Substitute.For<IPushNotificationUrlValidator>();
        IReadOnlyList<IPAddress> address = [IPAddress.Loopback];
        urls.ValidateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(address);   // no name is resolved in a test
        await using var app = await HostAsync(s =>
        {
            s.AddSingleton(sender);
            s.AddSingleton(urls);
            if (pushNotifications)
                ((AgentCard)s.Last(d => d.ServiceType == typeof(AgentCard)).ImplementationInstance!).Capabilities!.PushNotifications = true;
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var hers = await FinishedAsync(app, ClientOf(app, Alice), "how much is the Rossi order worth?", Secret, ct);
        var his = ClientOf(app, other);
        var hook = new Func<string, TaskPushNotificationConfig>(id => new() { TaskId = id, Url = "https://hooks.test/a2a" });

        var asks = new Dictionary<string, Func<string, Task>>
        {
            ["GetTask"]                        = id => his.GetTaskAsync(new GetTaskRequest { Id = id }, ct),
            ["GetTask, a wrong historyLength"] = id => his.GetTaskAsync(new GetTaskRequest { Id = id, HistoryLength = -1 }, ct),
            ["CancelTask"]                     = id => his.CancelTaskAsync(new CancelTaskRequest { Id = id }, ct),
            ["SubscribeToTask"]                = id => DrainAsync(his.SubscribeToTaskAsync(new SubscribeToTaskRequest { Id = id }, ct)),
            ["SendMessage"]                    = id => his.SendMessageAsync(Request("and then?", taskId: id), ct),
            ["SendMessage, another context"]   = id => his.SendMessageAsync(Request("and then?", taskId: id, contextId: "elsewhere"), ct),
            ["SendMessage, with a webhook"]    = id =>
            {
                var request = Request("and then?", taskId: id);
                request.Configuration = new SendMessageConfiguration { TaskPushNotificationConfig = hook(id) };
                return his.SendMessageAsync(request, ct);
            },
            ["SendStreamingMessage"]           = id => DrainAsync(his.SendStreamingMessageAsync(Request("and then?", taskId: id), ct)),
            ["CreateTaskPushNotification"]     = id => his.CreateTaskPushNotificationConfigAsync(hook(id), ct),
            ["GetTaskPushNotification"]        = id => his.GetTaskPushNotificationConfigAsync(new GetTaskPushNotificationConfigRequest { TaskId = id, Id = "one" }, ct),
            ["ListTaskPushNotifications"]      = id => his.ListTaskPushNotificationConfigsAsync(new ListTaskPushNotificationConfigsRequest { TaskId = id }, ct),
            ["DeleteTaskPushNotification"]     = id => his.DeleteTaskPushNotificationConfigAsync(new DeleteTaskPushNotificationConfigRequest { TaskId = id, Id = "one" }, ct),
        };

        using var scope = new AssertionScope();
        foreach (var (name, ask) in asks)
        {
            var missing = await AnswerAsync(ask, Guid.NewGuid().ToString("N"));
            missing.Should().NotBe("answered", "{0}: no task has that id", name);
            (await AnswerAsync(ask, hers.Id)).Should().Be(missing, "{0}: the task is not his, and he is not told that it exists", name);
        }
        sender.ReceivedCalls().Should().BeEmpty("nothing of her task is sent to an address of his");
        (await ClientOf(app, Alice).GetTaskAsync(new GetTaskRequest { Id = hers.Id }, ct)).Status.Message!.Parts[0].Text
            .Should().Be(Secret, "she reads it as before");
    }

    [Fact]
    public async Task A_caller_lists_only_its_own_tasks_and_their_number()
    {
        await using var app = await HostAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        A2AClient alice = ClientOf(app, Alice), bob = ClientOf(app, Bob), anonymous = ClientOf(app, Anonymous);
        var hers = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            hers.Add((await FinishedAsync(app, alice, "how much is the Rossi order worth?", Secret, ct)).Id);
            if (i < 2) await FinishedAsync(app, bob, "how many open orders?", "Two open orders.", ct);
        }
        var nobodys = await FinishedAsync(app, anonymous, "how many orders are open?", "Two, today.", ct);
        var herContext = (await alice.GetTaskAsync(new GetTaskRequest { Id = hers[0] }, ct)).ContextId;

        var his = await bob.ListTasksAsync(new ListTasksRequest(), ct);
        var hisOfHerContext = await bob.ListTasksAsync(new ListTasksRequest { ContextId = herContext }, ct);
        var ofNobody = await anonymous.ListTasksAsync(new ListTasksRequest(), ct);
        var first = await alice.ListTasksAsync(new ListTasksRequest { PageSize = 2 }, ct);
        var second = await alice.ListTasksAsync(new ListTasksRequest { PageSize = 2, PageToken = first.NextPageToken }, ct);
        var ofOneContext = await alice.ListTasksAsync(new ListTasksRequest { ContextId = herContext }, ct);

        using var scope = new AssertionScope();
        his.Tasks.Should().HaveCount(2);
        his.TotalSize.Should().Be(2, "how many tasks the others have is theirs too");
        JsonSerializer.Serialize(his, A2AJsonUtilities.DefaultOptions).Should().NotContain("Rossi").And.NotContain("4,210");
        hisOfHerContext.Tasks.Should().BeEmpty("her context id opens nothing");
        hisOfHerContext.TotalSize.Should().Be(0);

        // Nobody signed in: two such callers cannot be told apart, so neither is shown the other's tasks. The id, which is
        // random and only the caller that started the task was given, still reads it.
        ofNobody.Tasks.Should().BeEmpty();
        ofNobody.TotalSize.Should().Be(0);
        (await anonymous.GetTaskAsync(new GetTaskRequest { Id = nobodys.Id }, ct)).Status.State.Should().Be(TaskState.Completed);

        first.Tasks.Should().HaveCount(2);
        first.TotalSize.Should().Be(3);
        first.NextPageToken.Should().NotBeEmpty();
        second.Tasks.Should().ContainSingle();
        second.NextPageToken.Should().BeEmpty();
        first.Tasks.Concat(second.Tasks).Select(t => t.Id).Should().BeEquivalentTo(hers);
        ofOneContext.Tasks.Should().ContainSingle().Which.Id.Should().Be(hers[0]);
    }

    [Theory]
    [InlineData(0, null, null)]
    [InlineData(101, null, null)]
    [InlineData(null, -1, null)]
    [InlineData(null, null, "next")]
    [InlineData(null, null, "-1")]
    public async Task A_list_asked_wrongly_is_refused_as_the_SDK_refuses_it(int? pageSize, int? historyLength, string? pageToken)
    {
        await using var app = await HostAsync();
        ListTasksRequest Asked() => new() { PageSize = pageSize, HistoryLength = historyLength, PageToken = pageToken };
        // The SDK's own server, over the same store: what it answers is what a caller was answered before.
        var sdk = new A2AServer(app.Services.GetRequiredService<IAgentHandler>(), app.Services.GetRequiredService<ITaskStore>(),
            new ChannelEventNotifier(), Microsoft.Extensions.Logging.Abstractions.NullLogger<A2AServer>.Instance);
        var expected = (await FluentActions.Awaiting(() => sdk.ListTasksAsync(Asked(), null)).Should().ThrowAsync<A2AException>()).Which;

        foreach (var caller in new[] { Alice, Anonymous })
        {
            var refused = (await FluentActions.Awaiting(() => ClientOf(app, caller).ListTasksAsync(Asked()))
                .Should().ThrowAsync<A2AException>("{0} asked wrongly", caller)).Which;
            refused.ErrorCode.Should().Be(expected.ErrorCode);
            refused.Message.Should().Be(expected.Message);
        }
    }

    [Fact]
    public async Task Another_caller_does_not_stop_a_running_task_and_the_one_that_started_it_does()
    {
        await using var app = await HostAsync();
        var handler = (MentorAgentA2AHandler)app.Services.GetRequiredService<IAgentHandler>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        A2AClient alice = ClientOf(app, Alice), bob = ClientOf(app, Bob);

        // Told the task at once: the turn runs on after the request that started it has ended.
        var model = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Chat.BeforeRespond = () => model.Task;
        app.Chat.CallTool("count_open_orders").Say(Secret);
        try
        {
            var task = (await alice.SendMessageAsync(Request("how much is it worth?", returnImmediately: true), ct)).Task!;
            while (app.Chat.CallCount == 0) await Task.Delay(20, ct);

            var stopped = await AnswerAsync(id => bob.CancelTaskAsync(new CancelTaskRequest { Id = id }, ct), task.Id);
            var runningAfterHis = handler.RunningTasks;
            var stateAfterHis = (await alice.GetTaskAsync(new GetTaskRequest { Id = task.Id }, ct)).Status.State;
            model.SetResult();
            var ended = await EndedAsync(alice, task.Id, ct);

            stopped.Should().Be("TaskNotFound: Task '<id>' not found.");
            runningAfterHis.Should().Be(1, "his cancel does not reach her turn");
            stateAfterHis.Should().Be(TaskState.Working);
            ended.Should().Be(TaskState.Completed);

            // And hers does, on a second task.
            model = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = app.Chat.CallCount;
            app.Chat.CallTool("count_open_orders").Say(Secret);
            var second = (await alice.SendMessageAsync(Request("and the next one?", returnImmediately: true), ct)).Task!;
            while (app.Chat.CallCount == calls) await Task.Delay(20, ct);
            (await alice.CancelTaskAsync(new CancelTaskRequest { Id = second.Id }, ct)).Status.State.Should().Be(TaskState.Canceled);
        }
        finally
        {
            model.TrySetResult();   // or the host never stops
        }
    }

    [Fact]
    public async Task The_owner_follows_a_running_task_with_a_renewed_principal()
    {
        // Another principal for each request, as with a token renewed between two of them: the same person, other roles.
        await using var app = await ServerAppFactory.CreateAsync(
            configure: o =>
            {
                o.A2AServerEnabled = true;
                o.A2AServerUrl = "http://localhost/a2a";
                o.MemoryAutoCapture = false;
            },
            userId: Alice,
            roles: ["Admin"],
            configureApp: a =>
            {
                a.UseAuthentication();
                a.UseEndpoints(e => e.MapMentorAgentA2A());
            });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var before = new A2AClient(new Uri("http://localhost/a2a"), app.Client);
        var renewed = ClientOf(app, Alice);

        var model = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Chat.BeforeRespond = () => model.Task;
        app.Chat.CallTool("count_open_orders").Say(Secret);
        try
        {
            var task = (await before.SendMessageAsync(Request("how much is it worth?", returnImmediately: true), ct)).Task!;
            await using var events = renewed.SubscribeToTaskAsync(new SubscribeToTaskRequest { Id = task.Id }, ct).GetAsyncEnumerator(ct);
            (await events.MoveNextAsync()).Should().BeTrue("the stream opens on the task as it is");
            model.SetResult();
            var last = events.Current;
            while (await events.MoveNextAsync()) last = events.Current;

            last.StatusUpdate!.Status.State.Should().Be(TaskState.Completed);
            (await renewed.GetTaskAsync(new GetTaskRequest { Id = task.Id }, ct)).Status.State.Should().Be(TaskState.Completed);
            (await renewed.ListTasksAsync(new ListTasksRequest(), ct)).Tasks.Should().ContainSingle();
        }
        finally
        {
            model.TrySetResult();
        }
    }

    [Fact]
    public async Task A_context_id_of_another_caller_brings_nothing_of_its_conversation_and_a_task_cannot_be_given_away()
    {
        await using var app = await HostAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        A2AClient alice = ClientOf(app, Alice), bob = ClientOf(app, Bob);
        var hers = await FinishedAsync(app, alice, "how much is the Rossi order worth?", Secret, ct);
        var known = app.Chat.CallCount;

        // His request names her context, and says that its task is hers.
        app.Chat.CallTool("count_open_orders").Say("Two open orders.");
        var request = Request("what did I just ask you?", contextId: hers.ContextId);
        request.Metadata = hers.Metadata;
        request.Message.Metadata = hers.Metadata;
        var his = (await bob.SendMessageAsync(request, ct)).Task!;

        using var scope = new AssertionScope();
        hers.Metadata.Should().NotBeNull("the task says whose it is");
        his.ContextId.Should().Be(hers.ContextId, "a context id is the client's to choose");
        string.Join('\n', app.Chat.Calls.Skip(known).SelectMany(c => c.Messages).Select(m => m.Text))
            .Should().NotContain("Rossi").And.NotContain("4,210", "a task starts its own conversation");
        (await alice.ListTasksAsync(new ListTasksRequest { ContextId = hers.ContextId }, ct)).Tasks.Select(t => t.Id)
            .Should().Equal([hers.Id], "what he sends does not become hers");
        (await bob.ListTasksAsync(new ListTasksRequest { ContextId = hers.ContextId }, ct)).Tasks.Select(t => t.Id).Should().Equal(his.Id);
    }

    [Fact]
    public async Task The_owner_is_kept_in_the_task_so_it_goes_with_it()
    {
        await using var app = await HostAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var alice = ClientOf(app, Alice);
        var hers = await FinishedAsync(app, alice, "how much is the Rossi order worth?", Secret, ct);
        var store = app.Services.GetRequiredService<ITaskStore>();

        var stored = await store.GetTaskAsync(hers.Id, ct);
        await store.DeleteTaskAsync(hers.Id, ct);

        stored!.Metadata.Should().ContainKey(A2ATaskOwner.MetadataKey);
        stored.Metadata![A2ATaskOwner.MetadataKey].GetString().Should().NotContain(Alice, "an id is often an e-mail address");
        (await AnswerAsync(id => alice.GetTaskAsync(new GetTaskRequest { Id = id }, ct), hers.Id)).Should().StartWith("TaskNotFound");
        (await alice.ListTasksAsync(new ListTasksRequest(), ct)).TotalSize.Should().Be(0, "nothing of a removed task is left");
    }

    /// <summary>A store of the host's own, asked for its tasks a page at a time: the largest page it was asked for.</summary>
    private sealed class HostTaskStore : ITaskStore
    {
        private readonly InMemoryTaskStore _tasks = new();
        public int LargestPage { get; private set; }

        public Task<AgentTask?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default) => _tasks.GetTaskAsync(taskId, cancellationToken);
        public Task SaveTaskAsync(string taskId, AgentTask task, CancellationToken cancellationToken = default) => _tasks.SaveTaskAsync(taskId, task, cancellationToken);
        public Task DeleteTaskAsync(string taskId, CancellationToken cancellationToken = default) => _tasks.DeleteTaskAsync(taskId, cancellationToken);
        public Task<ListTasksResponse> ListTasksAsync(ListTasksRequest request, CancellationToken cancellationToken = default)
        {
            LargestPage = Math.Max(LargestPage, request.PageSize ?? 50);
            return _tasks.ListTasksAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task A_hosts_own_store_keeps_the_owner_and_is_read_to_its_last_page()
    {
        var store = new HostTaskStore();
        await using var app = await HostAsync(s => s.AddSingleton<ITaskStore>(store));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var alice = ClientOf(app, Alice);
        var hers = await FinishedAsync(app, alice, "how much is the Rossi order worth?", Secret, ct);
        for (var i = 1; i <= 250; i++)   // older ones: hers and nobody's, in turn, over three pages of the store
        {
            var id = Guid.NewGuid().ToString("N");
            await store.SaveTaskAsync(id, new AgentTask
            {
                Id        = id,
                ContextId = "an-older-one",
                Status    = new A2A.TaskStatus { State = TaskState.Completed, Timestamp = DateTimeOffset.UtcNow.AddMinutes(-i) },
                Metadata  = i % 2 == 0 ? hers.Metadata : null,
            }, ct);
        }

        var first = await alice.ListTasksAsync(new ListTasksRequest { PageSize = 100 }, ct);
        var second = await alice.ListTasksAsync(new ListTasksRequest { PageSize = 100, PageToken = first.NextPageToken }, ct);
        var his = await ClientOf(app, Bob).ListTasksAsync(new ListTasksRequest(), ct);

        first.TotalSize.Should().Be(126, "the one she sent and 125 of the older ones");
        first.Tasks.Should().HaveCount(100);
        second.Tasks.Should().HaveCount(26);
        second.NextPageToken.Should().BeEmpty();
        first.Tasks.Concat(second.Tasks).Select(t => t.Id).Should().OnlyHaveUniqueItems();
        his.TotalSize.Should().Be(0);
        store.LargestPage.Should().Be(100, "a host's store is asked no more than the SDK's own limit");
    }

    private static ClaimsPrincipal Principal(params Claim[] claims) => new(new ClaimsIdentity(claims, "Test"));

    [Fact]
    public void The_owner_is_the_claim_its_value_and_who_issued_it()
    {
        const string issuer = "https://login.test/one";
        var owner = A2ATaskOwner.Of(Principal(new Claim("sub", "42", null, issuer)));

        owner.Should().NotBeNull();
        A2ATaskOwner.Of(Principal(new Claim("sub", "42", null, issuer), new Claim("iat", "1800000000"), new Claim(ClaimTypes.Role, "Admin")))
            .Should().Be(owner, "a renewed token is the same person's");
        A2ATaskOwner.Of(Principal(new Claim("sub", "42", null, "https://login.test/two"))).Should().NotBe(owner, "two issuers number their users each on its own");
        A2ATaskOwner.Of(Principal(new Claim("oid", "42", null, issuer))).Should().NotBe(owner);
        A2ATaskOwner.Of(Principal(new Claim(ClaimTypes.Name, "42", null, issuer))).Should().NotBe(owner);
        A2ATaskOwner.Of(Principal(new Claim(ClaimTypes.Role, "Admin"))).Should().BeNull("a caller with no id cannot be told from another");
        A2ATaskOwner.Of(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "42")]))).Should().BeNull("not signed in");
        A2ATaskOwner.Of(null).Should().BeNull();
    }
}
