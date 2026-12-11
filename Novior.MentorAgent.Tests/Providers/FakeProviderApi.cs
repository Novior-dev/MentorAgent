using System.Net;
using System.Text;
using FluentAssertions;

namespace Novior.MentorAgent.Tests.Providers;

/// <summary>
/// One provider's API, in its documented format, answering any request with the text "Ciao." and 10 + 2 tokens. It
/// checks that the key reached it, where that provider takes it.
/// </summary>
internal sealed class FakeProviderApi(string provider, string key) : HttpMessageHandler
{
    private int _calls;
    internal int Calls => Volatile.Read(ref _calls);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        var sent = request.Headers.TryGetValues("x-api-key", out var anthropic) ? anthropic.First()
            : request.Headers.TryGetValues("x-goog-api-key", out var google) ? google.First()
            : request.Headers.Authorization?.Parameter
              ?? (request.RequestUri!.Query.Contains("key=" + key, StringComparison.Ordinal) ? key : null);
        sent.Should().Be(key, "the key reaches the provider when recording");

        var json = provider switch
        {
            "anthropic" => """{"id":"msg_1","type":"message","role":"assistant","model":"claude-sonnet-5-5","content":[{"type":"text","text":"Ciao."}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":2}}""",
            "google" => """{"candidates":[{"content":{"role":"model","parts":[{"text":"Ciao."}]},"finishReason":"STOP","index":0}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":2,"totalTokenCount":12},"modelVersion":"gemini-flash-latest","responseId":"r1"}""",
            _ => """{"id":"c1","object":"chat.completion","created":1,"model":"mistral-small-latest","choices":[{"index":0,"message":{"role":"assistant","content":"Ciao."},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12}}""",
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
    }
}
