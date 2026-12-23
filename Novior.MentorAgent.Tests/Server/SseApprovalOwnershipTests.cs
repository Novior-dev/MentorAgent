using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Novior.MentorAgent.Server.Hubs;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Server;

/// <summary>
/// Who may answer, through <c>POST /mentor/approve</c>, a confirmation raised on an SSE request (BUG-314).
///
/// <para>
/// BUG-058 gave the endpoint an owner to check for the confirmations raised on a hub connection, and left the others
/// as they were: a confirmation raised on <c>GET</c> or <c>POST /mentor/chat</c> had no owner on record, so the
/// endpoint checked nobody. Any caller that had its action id, signed in as somebody else or not signed in at all,
/// could approve the gated action or deny it, while its owner's stream waited for the answer.
/// </para>
///
/// <para>
/// The rule is now the hub's: the principal of the SSE request that raised the confirmation is its owner, and only
/// that principal answers it. An anonymous owner has nothing to compare, and keeps today's behaviour.
/// </para>
/// </summary>
public sealed class SseApprovalOwnershipTests
{
    private const string Question = "refund order 1001";

    private static async Task<ServerAppFactory> ScriptAsync(string? userId)
    {
        var app = await ServerAppFactory.CreateAsync(userId: userId);
        app.Chat!.CallTool("issue_refund", new { orderId = 1001 }).Say("Refund issued.");
        return app;
    }

    /// <summary>A request as <paramref name="user"/>; <c>"-"</c> is anonymous, <see langword="null"/> the host's default.</summary>
    private static HttpRequestMessage As(HttpMethod method, string url, string? user)
    {
        var request = new HttpRequestMessage(method, url);
        if (user is not null)
            request.Headers.Add(ServerAppFactory.AsUserHeader, user);
        return request;
    }

    private static Task<HttpResponseMessage> AnswerAsync(ServerAppFactory app, Guid actionId, bool approved, string? user)
        => app.Client.SendAsync(As(HttpMethod.Post,
            $"/mentor/approve?actionId={actionId}&approved={(approved ? "true" : "false")}", user));

    /// <summary>
    /// An SSE turn parked on its confirmation: the response held open, and what it has sent so far. It is read as it
    /// arrives, because a parked turn holds the response open on purpose.
    /// </summary>
    private sealed class ParkedStream : IAsyncDisposable
    {
        private readonly HttpResponseMessage _response;
        private readonly Stream _body;
        private readonly CancellationTokenSource _deadline;
        private readonly StringBuilder _received = new();
        private readonly byte[] _buffer = new byte[4096];

        private ParkedStream(HttpResponseMessage response, Stream body, CancellationTokenSource deadline)
            => (_response, _body, _deadline) = (response, body, deadline);

        public Guid ActionId { get; private set; }

        public string Received => _received.ToString();

        public static async Task<ParkedStream> OpenAsync(ServerAppFactory app, string? user, bool post = false)
        {
            var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var request = post
                ? As(HttpMethod.Post, "/mentor/chat", user)
                : As(HttpMethod.Get, "/mentor/chat?message=" + Uri.EscapeDataString(Question), user);
            if (post)
                request.Content = JsonContent.Create(new { message = Question });

            var response = await app.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.StatusCode.Should().Be(HttpStatusCode.OK, "the owner's own chat request is not refused");

            var parked = new ParkedStream(response, await response.Content.ReadAsStreamAsync(deadline.Token), deadline);
            var marker = "\"type\":\"confirmationRequired\"";
            (await parked.ReadUntilAsync(marker)).Should().BeTrue("the scripted tool call has to raise a confirmation");

            var line = parked.Received.Split('\n').First(l => l.Contains(marker));
            parked.ActionId = Guid.Parse(System.Text.Json.JsonDocument.Parse(line["data: ".Length..])
                .RootElement.GetProperty("actionId").GetString()!);
            return parked;
        }

        /// <summary>Reads until a whole frame holding <paramref name="marker"/> has arrived; false at the end or the deadline.</summary>
        public async Task<bool> ReadUntilAsync(string marker)
        {
            try
            {
                while (true)
                {
                    var text = _received.ToString();
                    var at = text.IndexOf(marker, StringComparison.Ordinal);
                    if (at >= 0 && text.IndexOf("\n\n", at, StringComparison.Ordinal) >= 0)
                        return true;

                    var read = await _body.ReadAsync(_buffer, _deadline.Token);
                    if (read == 0)
                        return false;
                    _received.Append(Encoding.UTF8.GetString(_buffer, 0, read));
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        /// <summary>Reads to the end of the response, which comes once the request's handler has returned.</summary>
        public async Task<bool> ReadToEndAsync()
        {
            try
            {
                while (true)
                {
                    var read = await _body.ReadAsync(_buffer, _deadline.Token);
                    if (read == 0)
                        return true;
                    _received.Append(Encoding.UTF8.GetString(_buffer, 0, read));
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _body.DisposeAsync();
            _response.Dispose();
            _deadline.Dispose();
        }
    }

    /// <summary>The owner answers last, so the parked turn ends: it has to be still waiting, and the stream reaches its end.</summary>
    private static async Task OwnerApprovesAndTheTurnEndsAsync(ServerAppFactory app, ParkedStream parked, string? owner)
    {
        (await AnswerAsync(app, parked.ActionId, approved: true, owner)).StatusCode
            .Should().Be(HttpStatusCode.OK, "the owner's answer finds the confirmation still waiting");
        (await parked.ReadUntilAsync("\"type\":\"completed\"")).Should()
            .BeTrue("once the owner's verdict is in, the same stream carries the turn to its end");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_signed_in_user_cannot_approve_a_confirmation_raised_over_sse_BUG_314(bool post)
    {
        await using var app = await ScriptAsync(userId: "ada");
        await using var parked = await ParkedStream.OpenAsync(app, "ada", post);

        var res = await AnswerAsync(app, parked.ActionId, approved: true, user: "bob");

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, "approving runs a gated action its owner has not answered");
        await OwnerApprovesAndTheTurnEndsAsync(app, parked, "ada");
    }

    [Fact]
    public async Task Another_signed_in_user_cannot_deny_it_either_BUG_314()
    {
        // Denying is the cheaper attack: it needs no timing luck, only the action id.
        await using var app = await ScriptAsync(userId: "ada");
        await using var parked = await ParkedStream.OpenAsync(app, "ada");

        var res = await AnswerAsync(app, parked.ActionId, approved: false, user: "bob");

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        // The owner's 200 is the proof that the denial did not count: an answered confirmation is a 404.
        await OwnerApprovesAndTheTurnEndsAsync(app, parked, "ada");
    }

    [Fact]
    public async Task An_anonymous_caller_cannot_answer_it_BUG_314()
    {
        // /mentor/approve is not among the endpoints configureTransports covers: on a host that requires a signed-in
        // user only through it, the endpoint still takes anonymous requests.
        await using var app = await ScriptAsync(userId: "ada");
        await using var parked = await ParkedStream.OpenAsync(app, "ada");

        var res = await AnswerAsync(app, parked.ActionId, approved: true, user: "-");

        res.StatusCode.Should().BeOneOf([HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden]);
        await OwnerApprovesAndTheTurnEndsAsync(app, parked, "ada");
    }

    [Fact]
    public async Task The_owner_answers_it_and_the_stream_carries_the_turn_to_its_end_BUG_314()
    {
        // The control: "nobody can answer anything" would pass every test above, and break HITL over SSE.
        await using var app = await ScriptAsync(userId: "ada");
        await using var parked = await ParkedStream.OpenAsync(app, "ada");

        await OwnerApprovesAndTheTurnEndsAsync(app, parked, "ada");
    }

    [Fact]
    public async Task A_host_without_authentication_keeps_working_over_sse_BUG_314()
    {
        // No principal on the request: nothing to compare, as on the hub.
        await using var app = await ScriptAsync(userId: null);
        await using var parked = await ParkedStream.OpenAsync(app, user: null);

        await OwnerApprovesAndTheTurnEndsAsync(app, parked, owner: null);
    }

    [Fact]
    public async Task The_owner_is_forgotten_once_the_stream_has_ended_BUG_314()
    {
        await using var app = await ScriptAsync(userId: "ada");
        var owners = app.Services.GetRequiredService<MentorApprovalOwners>();
        await using var parked = await ParkedStream.OpenAsync(app, "ada");

        owners.SseOwnerOf(parked.ActionId).Should().NotBeNull("the owner is recorded before the frame is sent");

        await OwnerApprovesAndTheTurnEndsAsync(app, parked, "ada");
        (await parked.ReadToEndAsync()).Should().BeTrue();

        owners.SseOwnerOf(parked.ActionId).Should().BeNull("an answered confirmation leaves no entry behind");
    }

    [Fact]
    public async Task The_owner_is_forgotten_when_the_client_goes_away_with_the_turn_waiting_BUG_314()
    {
        // An abandoned turn would otherwise leave one entry for the life of the process.
        await using var app = await ScriptAsync(userId: "ada");
        var owners = app.Services.GetRequiredService<MentorApprovalOwners>();
        var parked = await ParkedStream.OpenAsync(app, "ada");
        var actionId = parked.ActionId;

        await parked.DisposeAsync();   // the client goes away

        var until = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (owners.SseOwnerOf(actionId) is not null && DateTime.UtcNow < until)
            await Task.Delay(50);

        owners.SseOwnerOf(actionId).Should().BeNull("the end of the request ends its turn, and nothing is left to answer");
        (await AnswerAsync(app, actionId, approved: true, user: "bob")).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "the turn is over: no answer reaches it");
    }
}
