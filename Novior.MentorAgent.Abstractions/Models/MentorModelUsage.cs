namespace Novior.MentorAgent.Abstractions.Models;

/// <summary>Which configured model produced a usage record (dashboard #9 per-model breakdown).</summary>
public enum MentorModelKind
{
    /// <summary>The primary, cheap chat model (<c>MentorOptions.ChatClient</c>).</summary>
    Cheap = 0,

    /// <summary>The strong chat model used by routing (<c>MentorOptions.StrongChatClient</c>).</summary>
    Strong,

    /// <summary>The embedding model (<c>MentorOptions.EmbeddingGenerator</c>).</summary>
    Embedding,

    /// <summary>Any other / unclassified model id.</summary>
    Other,
}

/// <summary>
/// One time-bucket of usage, powering the dashboard's temporal charts (roadmap #9). Buckets are of
/// fixed width (<see cref="MentorMetricsSnapshot.SeriesBucketMinutes"/>) and aligned to wall-clock so
/// they can be summed across models by <see cref="Timestamp"/>.
/// </summary>
public sealed record MentorUsagePoint
{
    /// <summary>Bucket start (UTC).</summary>
    public DateTimeOffset Timestamp { get; init; }

    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long TotalTokens => InputTokens + OutputTokens;
    public long RequestCount { get; init; }

    /// <summary>Average full-response latency (ms) in this bucket, or <see langword="null"/> if unmeasured.</summary>
    public double? AvgLatencyMs { get; init; }
}

/// <summary>
/// Per-model usage, cost and time series for the admin dashboard (roadmap #9). One entry per distinct
/// model id and <see cref="Provider"/> seen at runtime — typically the cheap chat model, the strong
/// routing model, and the embedding model. Cost is populated only when <c>MentorOptions.ModelPricing</c>
/// has an entry for <see cref="ModelId"/>.
/// </summary>
public sealed record MentorModelUsage
{
    public required string ModelId { get; init; }

    /// <summary>
    /// The provider of the client that served <see cref="ModelId"/>, as that client names it in its
    /// <c>ChatClientMetadata.ProviderName</c> or <c>EmbeddingGeneratorMetadata.ProviderName</c>, or
    /// <see langword="null"/> when the client names none.
    ///
    /// <para>
    /// An entry stands for a model id <b>and</b> a provider: the same <see cref="ModelId"/> is in two
    /// entries only when two clients report it with two different providers, for example the cheap
    /// and the strong model on two services with the same deployment name. A call whose client names no
    /// provider counts in the entry of the one configured model with that id, and so does an entry of
    /// a snapshot saved before this property existed; with no such model, or two with different
    /// providers, it counts in the entry with no provider.
    /// </para>
    ///
    /// <para>
    /// It is the name the client reports, not the service it reaches: the client of
    /// <c>Microsoft.Extensions.AI.OpenAI</c> names <c>openai</c> for OpenAI and for Azure OpenAI alike,
    /// so the same id served by both is one entry. Cost is still looked up by <see cref="ModelId"/>
    /// alone, so two entries with the same id have the same price.
    /// </para>
    /// </summary>
    public string? Provider { get; init; }

    public MentorModelKind Kind { get; init; }

    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long TotalTokens => InputTokens + OutputTokens;
    public long RequestCount { get; init; }

    /// <summary>
    /// How many of <see cref="RequestCount"/> reached the provider but reported no token usage —
    /// in practice, turns the user stopped mid-stream.
    ///
    /// <para>
    /// Providers send usage in the final streaming update, so a cancelled stream never delivers it.
    /// Those calls are still billed, and billed for the entire input prompt, so omitting them
    /// understates spend; but their token counts are genuinely unknown and inventing a number —
    /// zero included — would quietly drag every per-request average down. They are therefore counted
    /// as requests, contribute nothing to the token totals, and are disclosed here (BUG-032).
    /// </para>
    /// </summary>
    public long RequestsWithoutUsage { get; init; }

    /// <summary>Average full-response latency (ms) across all calls, or <see langword="null"/>.</summary>
    public double? AvgLatencyMs { get; init; }

    /// <summary>Average time-to-first-byte (ms) for streaming calls, or <see langword="null"/>.</summary>
    public double? AvgTimeToFirstByteMs { get; init; }

    /// <summary>Estimated input cost, or <see langword="null"/> when no pricing is configured for this model.</summary>
    public decimal? InputCost { get; init; }

    /// <summary>Estimated output cost, or <see langword="null"/> when no pricing is configured.</summary>
    public decimal? OutputCost { get; init; }

    /// <summary>Estimated total cost, or <see langword="null"/> when pricing is not available.</summary>
    public decimal? TotalCost => InputCost is { } i && OutputCost is { } o ? i + o : null;

    /// <summary>Time-series buckets, oldest first.</summary>
    public IReadOnlyList<MentorUsagePoint> Series { get; init; } = [];
}
