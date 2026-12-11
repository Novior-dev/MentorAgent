using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace Novior.MentorAgent.Tests.Providers;

/// <summary>
/// 749 (1293) — the recordings themselves, before any scenario: a turn recorded through each provider's own client is
/// replayed with the same answer and the same usage, a request the recording does not hold fails without going to the
/// network, the date in the request does not change what it finds, and no recording holds a key. Tried without a key:
/// while recording, a fake of each provider's API (FakeProviderApi), in its documented format, stands in for the provider.
/// </summary>
public sealed class ProviderRecordingTests
{
    private static readonly Dictionary<string, string> Models = new()
    {
        ["anthropic"] = "claude-sonnet-5-5",
        ["google"]    = "gemini-flash-latest",
        ["mistral"]   = "mistral-small-latest",
    };

    // Shaped like real keys, so that a key written into a recording is found (ProviderRecording.Secrets).
    private static readonly Dictionary<string, string> Keys = new()
    {
        ["anthropic"] = "sk-ant-test0000000000000000000000000000",
        ["google"]    = "AIzaTest000000000000000000000000000000",
        ["mistral"]   = "sk-test0000000000000000000000000000",
    };

    public static TheoryData<string> Providers => new(ProviderClients.All);

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_turn_recorded_through_the_providers_own_client_is_replayed_with_the_same_answer(string provider)
    {
        var file = TempFile(provider);
        try
        {
            var fake = new FakeProviderApi(provider, Keys[provider]);
            var recorder = new RecordedHttpHandler(file, provider, "format", Models[provider], record: true, network: fake);
            var recorded = await ProviderClients.Create(provider, Models[provider], recorder, Keys[provider])
                                                .GetResponseAsync("Ciao?");
            recorder.Save();

            fake.Calls.Should().Be(1);
            recorded.Text.Should().Be("Ciao.");
            var text = await File.ReadAllTextAsync(file);
            ProviderRecording.Secrets(text).Should().BeEmpty("the key went to the provider and stayed out of the file");
            text.Should().NotContain(Keys[provider]);

            var replayer = new RecordedHttpHandler(file, provider, "format", Models[provider], record: false);
            var replayed = await ProviderClients.Create(provider, Models[provider], replayer).GetResponseAsync("Ciao?");

            replayed.Text.Should().Be("Ciao.");
            replayed.Usage!.InputTokenCount.Should().Be(10);
            replayed.Usage.OutputTokenCount.Should().Be(2);
            replayer.Answered.Should().ContainSingle();
            fake.Calls.Should().Be(1, "the replay never reaches the provider");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_request_the_recording_does_not_hold_fails_and_says_how_to_record_it(string provider)
    {
        var file = TempFile(provider);
        try
        {
            var recorder = new RecordedHttpHandler(file, provider, "format", Models[provider], record: true,
                network: new FakeProviderApi(provider, Keys[provider]));
            await ProviderClients.Create(provider, Models[provider], recorder, Keys[provider]).GetResponseAsync("Ciao?");
            recorder.Save();

            var replayer = new RecordedHttpHandler(file, provider, "format", Models[provider], record: false);
            var act = () => ProviderClients.Create(provider, Models[provider], replayer).GetResponseAsync("Salve?");

            // The SDK may wrap what its HTTP client threw: the message is looked for along the chain.
            (await act.Should().ThrowAsync<Exception>()).Which.ToString()
                .Should().Contain("No recorded answer").And.Contain("none with this body").And.Contain("registra-749.ps1");
            replayer.Answered.Should().BeEmpty();
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void The_date_and_time_of_the_context_and_the_order_of_the_keys_do_not_change_what_a_request_finds()
    {
        const string monday  = """{"model":"m","messages":[{"role":"system","content":"- Current date/time: Monday, December 07 2026, 10:00\n- User: Ada"}]}""";
        const string tuesday = """{"messages":[{"content":"- Current date/time: Tuesday, December 08 2026, 18:30\n- User: Ada","role":"system"}],"model":"m"}""";
        const string another = """{"model":"m","messages":[{"role":"system","content":"- Current date/time: Monday, December 07 2026, 10:00\n- User: Bob"}]}""";

        Key(monday).Should().Be(Key(tuesday));
        Key(monday).Should().NotBe(Key(another), "what the user is, or asks, is the request");
        RequestKey.Of("POST", "/v1/messages", null).Should().NotBe(RequestKey.Of("POST", "/v1/chat/completions", null));

        static string Key(string body) => RequestKey.Of("POST", "/v1/messages", RequestKey.Normalize(body));
    }

    [Fact]
    public void A_key_in_a_recording_is_found_and_never_written()
    {
        foreach (var (what, sample) in new[]
                 {
                     ("authorization", """{"headers":{"Authorization":"x"}}"""),
                     ("x-api-key", """{"x-api-key":"x"}"""),
                     ("x-goog-api-key", """{"x-goog-api-key":"x"}"""),
                     ("query", "/v1beta/models/m:generateContent?key=abc"),
                     ("anthropic", "sk-ant-api03-abcdefghijklmnopqrstuvwxyz"),
                     ("google", "AIzaSyA0123456789abcdefghijklmnopqrstuv"),
                     ("bearer", "Bearer abcdefghijklmnopqrstuvwxyz"),
                 })
            ProviderRecording.Secrets(sample).Should().NotBeEmpty(what);

        var file = TempFile("anthropic");
        var leaking = new ProviderRecording { Provider = "anthropic", Scenario = "leak" };
        leaking.Exchanges.Add(new ProviderRecording.Exchange { Body = """{"echo":"sk-ant-api03-abcdefghijklmnopqrstuvwxyz"}""" });

        var act = () => leaking.Save(file);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Not written*");
        File.Exists(file).Should().BeFalse();
    }

    [Fact]
    public void No_recording_in_the_repository_holds_a_key()
    {
        var files = Directory.Exists(ProviderRecording.Folder)
            ? Directory.GetFiles(ProviderRecording.Folder, "*.json", SearchOption.AllDirectories)
            : [];

        string.Join(", ", files.Where(f => ProviderRecording.Secrets(File.ReadAllText(f)).Count > 0)
                               .Select(f => Path.GetRelativePath(ProviderRecording.Folder, f)))
              .Should().BeEmpty();
    }

    private static string TempFile(string provider)
        => Path.Combine(Path.GetTempPath(), $"mentoragent-recording-{provider}-{Guid.NewGuid():N}.json");
}
