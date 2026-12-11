using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Middleware;
using Novior.MentorAgent.Options;
using Xunit;

namespace Novior.MentorAgent.Tests.Providers;

/// <summary>
/// 749 (1292, for the bridge's 1965) — with the chat clients of Anthropic, Google and Mistral, the span of a call to the
/// model, as the library traces it (<see cref="ModelCallSpanTags.Traced"/>), says which provider and which model answered
/// and how many tokens it took: what the bridge needs to count the costs of each provider. And who made the call, as with
/// OpenAI. A provider's chat client names itself in its <see cref="ChatClientMetadata"/>; Mistral, reached with the
/// OpenAI client on its compatible endpoint, is named by the endpoint's address.
/// </summary>
public sealed class ProviderSpanTests
{
    private static readonly Dictionary<string, string> Models = new()
    {
        ["anthropic"] = "claude-sonnet-5-5",
        ["google"]    = "gemini-flash-latest",
        ["mistral"]   = "mistral-small-latest",
    };

    private static readonly Dictionary<string, string> Keys = new()
    {
        ["anthropic"] = "sk-ant-test0000000000000000000000000000",
        ["google"]    = "AIzaTest000000000000000000000000000000",
        ["mistral"]   = "sk-test0000000000000000000000000000",
    };

    // What each SDK writes, read from Anthropic 13.3.0, Google.GenAI 1.27.0 and OpenAI's client: a new version that
    // renames its provider turns this red, and the costs counted by provider need to know. The OpenAI client names
    // Mistral "openai": Mistral is told by the endpoint's address.
    private static readonly Dictionary<string, string> Named = new()
    {
        ["anthropic"] = "anthropic",
        ["google"]    = "gcp.gen_ai",
        ["mistral"]   = "openai",
    };

    private static readonly Dictionary<string, string> Address = new()
    {
        ["anthropic"] = "api.anthropic.com",
        ["google"]    = "generativelanguage.googleapis.com",
        ["mistral"]   = "api.mistral.ai",
    };

    public static TheoryData<string> Providers => new(ProviderClients.All);

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_call_to_the_model_says_the_provider_the_model_the_tokens_and_who_made_it(string provider)
    {
        var source = $"mentoragent-spans-{provider}-{Guid.NewGuid():N}";
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { lock (spans) spans.Add(a); },
        };
        ActivitySource.AddActivityListener(listener);

        // Recorded against the fake of the provider's API, not replayed: no recording file is needed here.
        var file = Path.Combine(Path.GetTempPath(), $"mentoragent-spans-{provider}-{Guid.NewGuid():N}.json");
        var wire = new RecordedHttpHandler(file, provider, "spans", Models[provider], record: true,
            network: new FakeProviderApi(provider, Keys[provider]));
        var providerClient = ProviderClients.Create(provider, Models[provider], wire, Keys[provider]);
        var named = providerClient.GetService<ChatClientMetadata>()?.ProviderName;
        var traced = ModelCallSpanTags.Traced(providerClient,
            new ModelCallAttribution(MentorAgentKind.Coordinator, () => "Mentor", MentorModelCallPurpose.Reply),
            new MentorOptions
            {
                AppName = "Spans", ScanAssemblies = [typeof(ProviderSpanTests).Assembly],
                EnableObservability = true, ObservabilitySourceName = source,
            });

        await traced.GetResponseAsync("Ciao?");

        var span = spans.Should().ContainSingle(s => (string?)s.GetTagItem("gen_ai.operation.name") == "chat").Subject;
        named.Should().Be(Named[provider], $"the {provider} client names its provider so");
        span.GetTagItem("gen_ai.provider.name").Should().Be(named);
        span.GetTagItem("server.address").Should().Be(Address[provider]);
        span.GetTagItem("gen_ai.request.model").Should().Be(Models[provider]);
        Convert.ToInt64(span.GetTagItem("gen_ai.usage.input_tokens")).Should().Be(10);
        Convert.ToInt64(span.GetTagItem("gen_ai.usage.output_tokens")).Should().Be(2);
        span.GetTagItem("gen_ai.agent.name").Should().Be("Mentor");
        span.GetTagItem("mentoragent.model.purpose").Should().Be("reply");
    }
}
