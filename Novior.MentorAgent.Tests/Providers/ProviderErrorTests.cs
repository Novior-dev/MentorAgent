using System.Net;
using System.Text;
using FluentAssertions;
using Novior.MentorAgent.Abstractions.Core;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Providers;

/// <summary>
/// 749 (1293) — what the user reads when a provider fails, through each provider's own client: the error as the provider
/// writes it, by hand, never recorded and never sent. A refused key and a failure of the provider stay the generic
/// sentence, which names nothing of the operator's; a provider that is busy, by any of its words — 429 everywhere,
/// Anthropic's 529 "overloaded", Google's <c>RESOURCE_EXHAUSTED</c> — tells the user to try again in a moment
/// (<see cref="Novior.MentorAgent.Core.ProviderErrorClassifier"/>).
/// </summary>
public sealed class ProviderErrorTests
{
    private static readonly MentorLocalizer En = new(MentorLanguage.English);

    private static readonly Dictionary<string, string> Models = new()
    {
        ["anthropic"] = "claude-sonnet-5-5",
        ["google"]    = "gemini-flash-latest",
        ["mistral"]   = "mistral-small-latest",
    };

    public static TheoryData<string, int, string> Failures => new()
    {
        { "anthropic", 401, "error.generic" },
        { "anthropic", 429, "error.providerBusy" },
        { "anthropic", 500, "error.generic" },
        { "anthropic", 529, "error.providerBusy" },
        { "google", 401, "error.generic" },
        { "google", 429, "error.providerBusy" },
        { "google", 500, "error.generic" },
        { "mistral", 401, "error.generic" },
        { "mistral", 429, "error.providerBusy" },
        { "mistral", 500, "error.generic" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_provider_that_fails_is_told_to_the_user_by_what_they_can_do_about_it(string provider, int status, string expected)
    {
        var api = new FailingProviderApi(provider, status);
        var client = ProviderClients.Create(provider, Models[provider], api, "sk-test0000000000000000000000000000");
        await using var host = MentorHostFixture.Create(o =>
        {
            o.ChatClient = client;
            o.Language = MentorLanguage.English;
            o.MemoryAutoCapture = false;
        }, withChatClient: false);
        var shown = new List<string>();
        host.Get<IMentorStateService>().OnError += e => { lock (shown) shown.Add(e); };

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await host.RunTurnAsync("Hello, how are you?", deadline.Token);

        api.Calls.Should().BeGreaterThan(0, "the provider's client was called");
        shown.Should().ContainSingle().Which.Should().Be(En.Get(expected),
            "{0} answering {1} is {2} (logged: {3})", provider, status, expected, host.Logs.ExceptionText);
    }

    /// <summary>A provider that answers every request with <paramref name="status"/>, in its own words.</summary>
    private sealed class FailingProviderApi(string provider, int status) : HttpMessageHandler
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            var body = (provider, status) switch
            {
                ("anthropic", 401) => """{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}""",
                ("anthropic", 429) => """{"type":"error","error":{"type":"rate_limit_error","message":"This request would exceed the rate limit for your organization of 50 requests per minute."}}""",
                ("anthropic", 529) => """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""",
                ("anthropic", _) => """{"type":"error","error":{"type":"api_error","message":"Internal server error"}}""",
                ("google", 401) => """{"error":{"code":401,"message":"API key not valid. Please pass a valid API key.","status":"UNAUTHENTICATED"}}""",
                ("google", 429) => """{"error":{"code":429,"message":"Resource has been exhausted (e.g. check quota).","status":"RESOURCE_EXHAUSTED"}}""",
                ("google", _) => """{"error":{"code":500,"message":"Internal error encountered.","status":"INTERNAL"}}""",
                (_, 401) => """{"message":"Unauthorized","request_id":"r1"}""",
                (_, 429) => """{"message":"Requests rate limit exceeded","request_id":"r1"}""",
                _ => """{"message":"Internal server error","request_id":"r1"}""",
            };
            var response = new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            // The SDKs retry a busy or failing provider: told to wait nothing, the test does not wait either.
            response.Headers.TryAddWithoutValidation("retry-after-ms", "1");
            response.Headers.TryAddWithoutValidation("retry-after", "0");
            return Task.FromResult(response);
        }
    }
}
