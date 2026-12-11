using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;

namespace Novior.MentorAgent.Tests.Providers;

/// <summary>
/// 749 — the chat clients of the three providers, each the <c>IChatClient</c> of the provider's own SDK, with
/// <see cref="RecordedHttpHandler"/> in its HTTP client. Mistral is reached with the OpenAI client on its compatible
/// endpoint: Mistral.SDK 2.3.1 loads with Microsoft.Extensions.AI 11 but loses the tool's turn (1060).
/// </summary>
internal static class ProviderClients
{
    internal static readonly string[] All = ["anthropic", "google", "mistral"];

    /// <summary>The environment variable of the provider's key, read only when recording.</summary>
    internal static string KeyVariable(string provider) => provider switch
    {
        "anthropic" => "ANTHROPIC_API_KEY",
        "google"    => "GEMINI_API_KEY",
        "mistral"   => "MISTRAL_API_KEY",
        _           => throw new ArgumentOutOfRangeException(nameof(provider), provider, "no such provider"),
    };

    /// <summary>
    /// The provider's chat client over <paramref name="handler"/>. A replay sends nothing anywhere, so it needs no key;
    /// the SDKs only want one to be there.
    /// </summary>
    internal static IChatClient Create(string provider, string model, HttpMessageHandler handler, string? key = null)
    {
        key ??= "replay";
        var http = new HttpClient(handler, disposeHandler: false);
        return provider switch
        {
            "anthropic" => new Anthropic.AnthropicClient { ApiKey = key, HttpClient = http }.AsIChatClient(model),
            "google" => new Google.GenAI.Client(apiKey: key,
                    clientOptions: new Google.GenAI.Types.ClientOptions { HttpClientFactory = () => http })
                .AsIChatClient(model),
            "mistral" => new OpenAI.Chat.ChatClient(model, new ApiKeyCredential(key), new OpenAI.OpenAIClientOptions
                {
                    Endpoint = new Uri("https://api.mistral.ai/v1"),
                    Transport = new HttpClientPipelineTransport(http),
                }).AsIChatClient(),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "no such provider"),
        };
    }
}
