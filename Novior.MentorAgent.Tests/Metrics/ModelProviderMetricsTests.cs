using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Middleware;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Tests.Fakes;
using Xunit;
// Microsoft.Extensions.AI has its own RoutingChatClient since 10.9.
using RoutingChatClient = Novior.MentorAgent.Middleware.RoutingChatClient;

namespace Novior.MentorAgent.Tests.Metrics;

/// <summary>
/// Story 2183 — the provider of the model in the metrics. A row of <see cref="MentorMetricsSnapshot.Models"/> is a model
/// id <b>and</b> the provider its client names (<see cref="MentorModelUsage.Provider"/>): the same deployment name on two
/// services is two rows, each with its own requests, tokens and kind. A client that names no provider keeps the one row
/// it had, and so does a snapshot saved before the provider was recorded.
/// </summary>
public sealed class ModelProviderMetricsTests
{
    private const string Deployment = "gpt-4.1";
    private const string OpenAi = "openai";
    private const string Inference = "azure.ai.inference";
    private const string Embeddings = "text-embedding-3-small";

    private sealed record Rig(IChatClient Pipeline, MentorMetrics Metrics, FakeChatClient Cheap, FakeChatClient Strong);

    /// <summary>
    /// The production order: the router innermost, the token counter just outside it. The cheap and the strong model have
    /// one deployment name on two providers, and both answer with no model id, as Azure OpenAI does: the router names the
    /// deployment, and only the router knows which provider served — the metadata it passes on is the cheap client's.
    /// </summary>
    private static Rig Build(Func<bool> escalate)
    {
        var cheap  = new FakeChatClient { ModelId = "", DeploymentId = Deployment, ProviderName = OpenAi };
        var strong = new FakeChatClient { ModelId = "", DeploymentId = Deployment, ProviderName = Inference };
        var metrics = Metrics(cheap, strong);

        var routing = new RoutingChatClient(
            cheap, strong, MentorRoutingStrategy.Custom, NullLogger.Instance,
            custom: (_, _) => Task.FromResult(escalate()));

        return new Rig(new TokenUsageChatClient(routing, new MentorTokenUsage(), metrics, NullLogger.Instance), metrics, cheap, strong);
    }

    /// <summary>The metrics of an application with these clients, as the orchestrator leaves them.</summary>
    private static MentorMetrics Metrics(
        IChatClient? chat, IChatClient? strong = null, IEmbeddingGenerator<string, Embedding<float>>? embeddings = null,
        bool configured = true)
    {
        var metrics = new MentorMetrics(new MentorTokenUsage(), new OptionsWrapper<MentorOptions>(new MentorOptions
        {
            AppName = "TestApp",
            ScanAssemblies = [],
            ChatClient = chat,
            StrongChatClient = strong,
            EmbeddingGenerator = embeddings,
        }));
        if (configured) metrics.EnsureConfiguredModels();
        return metrics;
    }

    private static async Task AskAsync(IChatClient pipeline, string text, bool streaming)
    {
        List<ChatMessage> messages = [new(ChatRole.User, text)];
        if (streaming)
            await foreach (var _ in pipeline.GetStreamingResponseAsync(messages)) { }
        else
            await pipeline.GetResponseAsync(messages);
    }

    private static List<MentorModelUsage> RowsOf(MentorMetrics metrics, string id)
        => metrics.GetSnapshot().Models.Where(m => m.ModelId == id).ToList();

    // ── One id, two providers ───────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_deployment_on_two_providers_is_two_rows_each_with_the_calls_it_served(bool streaming)
    {
        var escalate = false;
        var rig = Build(() => escalate);
        rig.Cheap.SayWithUsage("cheap answer", 100, 10);
        rig.Strong.SayWithUsage("strong answer", 200, 20);

        await AskAsync(rig.Pipeline, "hello", streaming);
        escalate = true;
        await AskAsync(rig.Pipeline, "something hard", streaming);

        var rows = RowsOf(rig.Metrics, Deployment);
        rows.Should().HaveCount(2, "the same deployment name on two services is two models");

        var cheap = rows.Single(r => r.Provider == OpenAi);
        cheap.Kind.Should().Be(MentorModelKind.Cheap);
        cheap.RequestCount.Should().Be(1);
        cheap.InputTokens.Should().Be(100);

        var strong = rows.Single(r => r.Provider == Inference);
        strong.Kind.Should().Be(MentorModelKind.Strong);
        strong.RequestCount.Should().Be(1, "the escalated turn is the strong provider's, though the router answers for its metadata with the cheap client's");
        strong.InputTokens.Should().Be(200);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(OpenAi)]
    public async Task A_model_is_one_row_with_the_provider_its_client_names_or_with_none(string? provider)
    {
        var chat = new FakeChatClient { ModelId = "", DeploymentId = Deployment, ProviderName = provider };
        chat.SayWithUsage("answer", 100, 10);
        var metrics = Metrics(chat);
        var pipeline = new TokenUsageChatClient(chat, new MentorTokenUsage(), metrics, NullLogger.Instance);

        await pipeline.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]);

        var row = RowsOf(metrics, Deployment).Should().ContainSingle(
            "the row the dashboard shows before the first call is the row the call counts in").Subject;
        row.Provider.Should().Be(provider, "a client that names no provider keeps the row it had before the provider was recorded");
        row.Kind.Should().Be(MentorModelKind.Cheap);
        row.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task An_embedding_call_counts_in_the_row_of_its_model_and_the_provider_its_generator_names()
    {
        var generator = new NamedGenerator(new FakeEmbeddingGenerator(), new EmbeddingGeneratorMetadata(OpenAi, defaultModelId: Embeddings));
        var metrics = Metrics(chat: null, embeddings: generator);
        var metered = new MeteringEmbeddingGenerator(generator, metrics);

        await metered.GenerateAsync(["hello"]);

        var row = RowsOf(metrics, Embeddings).Should().ContainSingle().Subject;
        row.Provider.Should().Be(OpenAi);
        row.Kind.Should().Be(MentorModelKind.Embedding);
        row.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task A_configured_id_that_a_client_reports_with_another_provider_is_Other()
    {
        var chat  = new FakeChatClient { ModelId = "", DeploymentId = Deployment, ProviderName = OpenAi };
        var other = new FakeChatClient { ModelId = "", DeploymentId = Deployment, ProviderName = Inference };
        other.SayWithUsage("answer", 100, 10);
        var metrics = Metrics(chat);

        // A client of the application's own — a specialist's, say — on another service with the same deployment name.
        await new TokenUsageChatClient(other, new MentorTokenUsage(), metrics, NullLogger.Instance)
            .GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]);

        var rows = RowsOf(metrics, Deployment);
        rows.Single(r => r.Provider == OpenAi).Kind.Should().Be(MentorModelKind.Cheap);
        var served = rows.Single(r => r.Provider == Inference);
        served.Kind.Should().Be(MentorModelKind.Other, "the cheap model is its id on its own provider: the same name on another is another model");
        served.RequestCount.Should().Be(1);
    }

    // ── Snapshots saved before the provider was recorded ────────────────────────

    [Fact]
    public async Task A_row_saved_before_the_provider_was_recorded_goes_on_in_the_row_of_its_configured_model()
    {
        var chat = new FakeChatClient { ModelId = "", DeploymentId = Deployment, ProviderName = OpenAi };
        chat.SayWithUsage("answer", 100, 10);

        // Seeded at startup, before the orchestrator reads the configured models (MentorMetricsPersistenceService).
        var metrics = Metrics(chat, configured: false);
        metrics.Seed(new MentorMetricsSnapshot
        {
            TotalInputTokens = 1_000, TotalOutputTokens = 100, RequestCount = 10,
            Models =
            [
                new MentorModelUsage
                {
                    ModelId = Deployment, Kind = MentorModelKind.Cheap,
                    InputTokens = 1_000, OutputTokens = 100, RequestCount = 10,
                },
            ],
        });
        metrics.EnsureConfiguredModels();

        await new TokenUsageChatClient(chat, new MentorTokenUsage(), metrics, NullLogger.Instance)
            .GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]);

        var row = RowsOf(metrics, Deployment).Should().ContainSingle(
            "one model before the update and after it: the saved totals and the new ones in one row").Subject;
        row.Provider.Should().Be(OpenAi);
        row.RequestCount.Should().Be(11);
        row.InputTokens.Should().Be(1_100);
    }

    [Fact]
    public void A_saved_row_of_an_id_that_two_providers_serve_stays_a_row_of_its_own()
    {
        var cheap  = new FakeChatClient { DeploymentId = Deployment, ProviderName = OpenAi };
        var strong = new FakeChatClient { DeploymentId = Deployment, ProviderName = Inference };
        var metrics = Metrics(cheap, strong, configured: false);

        metrics.Seed(new MentorMetricsSnapshot
        {
            Models = [new MentorModelUsage { ModelId = Deployment, Kind = MentorModelKind.Cheap, InputTokens = 1_000, RequestCount = 10 }],
        });

        var rows = RowsOf(metrics, Deployment);
        rows.Should().HaveCount(3, "the saved totals are of both providers, and neither row can take them");
        rows.Single(r => r.Provider is null).RequestCount.Should().Be(10);
        rows.Where(r => r.Provider is not null).Should().OnlyContain(r => r.RequestCount == 0);
    }

    [Fact]
    public void Two_saved_rows_that_land_on_one_model_add_up()
    {
        var chat = new FakeChatClient { DeploymentId = Deployment, ProviderName = OpenAi };
        var metrics = Metrics(chat, configured: false);
        var hour = DateTimeOffset.UtcNow.AddHours(-1);

        metrics.Seed(new MentorMetricsSnapshot
        {
            Models =
            [
                new MentorModelUsage
                {
                    ModelId = Deployment, Kind = MentorModelKind.Cheap, InputTokens = 1_000, RequestCount = 10,
                    Series = [new MentorUsagePoint { Timestamp = hour, InputTokens = 1_000, RequestCount = 10 }],
                },
                new MentorModelUsage
                {
                    ModelId = Deployment, Provider = OpenAi, Kind = MentorModelKind.Cheap, InputTokens = 500, RequestCount = 5,
                    Series = [new MentorUsagePoint { Timestamp = hour, InputTokens = 500, RequestCount = 5 }],
                },
            ],
        });

        var row = RowsOf(metrics, Deployment).Should().ContainSingle("neither saved row overwrites the other").Subject;
        row.RequestCount.Should().Be(15);
        row.InputTokens.Should().Be(1_500);
        row.Series.Should().ContainSingle().Which.RequestCount.Should().Be(15);
    }

    // ── The router's mark stays inside ──────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_routers_mark_of_the_provider_does_not_reach_the_application(bool escalate)
    {
        var rig = Build(() => escalate);
        foreach (var client in new[] { rig.Cheap, rig.Strong })
        {
            client.Respond((_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant, "an answer"))
            {
                AdditionalProperties = new() { ["own"] = 1 },
            });
            client.Respond((_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant, "an answer streamed"))
            {
                AdditionalProperties = new() { ["own"] = 1 },
            });
            client.SayWithUsage("a bare answer", 10, 1);
        }

        var response = await rig.Pipeline.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]);
        response.AdditionalProperties!.ContainsKey(RoutingChatClient.ServedProviderKey).Should().BeFalse();
        response.AdditionalProperties.ContainsKey("own").Should().BeTrue("the provider's own properties still arrive");

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in rig.Pipeline.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]))
            updates.Add(update);
        updates.Should().NotBeEmpty();
        updates.Should().OnlyContain(u => u.AdditionalProperties == null || !u.AdditionalProperties.ContainsKey(RoutingChatClient.ServedProviderKey));

        var bare = await rig.Pipeline.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]);
        (bare.AdditionalProperties is null).Should().BeTrue("a response that had no properties of its own arrives with none");

        RowsOf(rig.Metrics, Deployment).Single(r => r.Provider == (escalate ? Inference : OpenAi))
            .RequestCount.Should().Be(3);
    }

    /// <summary>A generator that names its provider and its model, as a real one does.</summary>
    private sealed class NamedGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, EmbeddingGeneratorMetadata metadata)
        : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
    {
        public override object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType == typeof(EmbeddingGeneratorMetadata) ? metadata : base.GetService(serviceType, serviceKey);
    }
}
