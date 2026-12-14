using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Novior.MentorAgent.Abstractions.Core;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Providers;

/// <summary>
/// BUG-305 — a call to the model that timed out ended the turn with nothing on screen. The model's client reports its
/// own timeout as a cancellation: HttpClient's 100 seconds throw a <see cref="TaskCanceledException"/> with a
/// <see cref="TimeoutException"/> inside, and so does the provider SDK's network timeout. The turn took every
/// <see cref="OperationCanceledException"/> for the user's Stop: no error shown, none counted, <c>OnException</c> never
/// called. Only the turn's own cancellation (Stop, the connection closing) is a Stop now; any other is a failure.
/// </summary>
public sealed class ModelTimeoutTests
{
    private static readonly MentorLocalizer En = new(MentorLanguage.English);

    private const string CouldNotStart = "The assistant could not start. Please reload the page.";

    [Fact]
    public async Task A_model_call_that_times_out_is_an_error_the_user_reads_and_the_metrics_count()
    {
        var client = new ModelClient(timesOut: true);
        Exception? handed = null;
        await using var host = Host(client, o => o.OnException = ex => { handed = ex; return null; });
        var shown = Errors(host);

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await host.RunTurnAsync("Hello, how are you?", deadline.Token);

        client.Calls.Should().BeGreaterThan(0, "the model's client was called");
        shown.Should().ContainSingle().Which.Should().Be(En.Get("error.timeout"),
            "a timeout is told to the user (logged: {0})", host.Logs.ExceptionText);
        host.Get<IMentorMetrics>().GetSnapshot().ErrorCount.Should().Be(1, "the failed turn is counted");
        handed.Should().BeOfType<TaskCanceledException>("the application's OnException sees the failure");
    }

    [Fact]
    public async Task Stop_while_the_model_answers_still_ends_the_turn_with_no_error()
    {
        var client = new ModelClient(timesOut: false);
        await using var host = Host(client);
        var shown = Errors(host);

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var turn = host.RunTurnAsync("Hello, how are you?", deadline.Token);
        await client.Entered.WaitAsync(deadline.Token);
        host.Orchestrator.CancelCurrentRequest();   // the Stop button
        await turn;

        shown.Should().BeEmpty("the user stopped the turn (logged: {0})", host.Logs.ExceptionText);
        host.Get<IMentorMetrics>().GetSnapshot().ErrorCount.Should().Be(0);
    }

    [Fact]
    public async Task A_connection_that_closes_while_the_model_answers_ends_the_turn_with_no_error()
    {
        var client = new ModelClient(timesOut: false);
        await using var host = Host(client);
        var shown = Errors(host);

        using var connection = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var turn = host.RunTurnAsync("Hello, how are you?", connection.Token);
        await client.Entered.WaitAsync(TimeSpan.FromMinutes(1));
        await connection.CancelAsync();   // the caller's token: the hub's connection, the request's abort
        await turn;

        shown.Should().BeEmpty("nobody is left to read it (logged: {0})", host.Logs.ExceptionText);
        host.Get<IMentorMetrics>().GetSnapshot().ErrorCount.Should().Be(0);
    }

    [Fact]
    public async Task A_timeout_while_the_assistant_starts_is_told_as_a_start_that_failed()
    {
        // The start builds the coordinator, connects the MCP servers and reads the skills: a timeout in any of them is a
        // cancellation the turn did not ask for. The host's pipeline hook runs in the same build, so it stands in here.
        await using var host = MentorHostFixture.Create(configure: o =>
        {
            o.Language = MentorLanguage.English;
            o.ConfigureChatClientPipeline = _ => throw new TaskCanceledException("A task was canceled.");
        });
        var shown = Errors(host);

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await host.RunTurnAsync("Hello, how are you?", deadline.Token);

        shown.Should().ContainSingle().Which.Should().Be(CouldNotStart, "logged: {0}", host.Logs.ExceptionText);
    }

    private static MentorHostFixture Host(IChatClient client, Action<Novior.MentorAgent.Options.MentorOptions>? configure = null)
        => MentorHostFixture.Create(o =>
        {
            o.ChatClient = client;
            o.Language = MentorLanguage.English;
            o.MemoryAutoCapture = false;
            configure?.Invoke(o);
        }, withChatClient: false);

    private static List<string> Errors(MentorHostFixture host)
    {
        var shown = new List<string>();
        host.Get<IMentorStateService>().OnError += e => { lock (shown) shown.Add(e); };
        return shown;
    }

    /// <summary>
    /// A model that never answers. With <c>timesOut</c> it fails the way HttpClient does when its Timeout elapses;
    /// without, it waits until the turn is cancelled.
    /// </summary>
    private sealed class ModelClient(bool timesOut) : IChatClient
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);
        internal Task Entered => _entered.Task;

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await NeverAnswerAsync(cancellationToken);
            throw new InvalidOperationException("unreachable");
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await NeverAnswerAsync(cancellationToken);
            yield break;
        }

        private async Task NeverAnswerAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            _entered.TrySetResult();
            await Task.Yield();
            if (timesOut)
                throw new TaskCanceledException(
                    "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.",
                    new TimeoutException("The operation was canceled."));
            await Task.Delay(Timeout.Infinite, ct);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
