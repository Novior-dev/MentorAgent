using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Options;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Novior.MentorAgent.Core;

/// <summary>
/// Thread-safe, process-wide implementation of <see cref="IMentorMetrics"/> that feeds the admin
/// token &amp; cost dashboard (roadmap #9). Usage is bucketed <b>per model</b> — the cheap chat model,
/// the strong routing model and the embedding model are tracked separately (tokens, requests, latency)
/// with an hourly time series for the temporal charts. Cost is computed per model, only for models
/// present in <see cref="MentorOptions.ModelPricing"/>. Conversation-level counters (turns, errors,
/// guardrail blocks, top actions) are model-independent.
///
/// <para>
/// With an <c>IMentorTenantResolver</c> registered, what a tenant's turn or MCP call records counts in the instance's figures
/// and in that tenant's, read with <see cref="GetSnapshot(string)"/>. A tenant's figures are kept in RAM since
/// the process started: <see cref="IMentorMetricsStore"/> saves and seeds the instance's only.
/// </para>
/// </summary>
public sealed class MentorMetrics : IMentorMetrics
{
    private const int BucketMinutes = 60; // hourly time-series buckets

    private readonly MentorTokenUsage _tokens;
    private readonly MentorOptions _options;

    // The instance's figures, and each tenant's (story 156).
    private readonly Tally _all = new();
    private readonly ConcurrentDictionary<string, Tally> _tenants = new(StringComparer.Ordinal);

    /// <summary>Primary (cheap) chat model id — set once by the orchestrator. Also used for pricing lookup.</summary>
    public string? ModelId { get; set; }

    /// <summary>Strong routing model id (roadmap #11), set by the orchestrator when configured.</summary>
    public string? StrongModelId { get; set; }

    /// <summary>Embedding model id, set by the orchestrator when an embedding generator is configured.</summary>
    public string? EmbeddingModelId { get; set; }

    public MentorMetrics(MentorTokenUsage tokens, IOptions<MentorOptions> options)
    {
        _tokens = tokens;
        _options = options.Value;
    }

    public void RecordTurn()           => Record(static t => Interlocked.Increment(ref t.Turns));
    public void RecordServed()         => Record(static t => Interlocked.Increment(ref t.Served));
    public void RecordError()          => Record(static t => Interlocked.Increment(ref t.Errors));
    public void RecordGuardrailBlock() => Record(static t => Interlocked.Increment(ref t.GuardrailBlocks));

    public void RecordToolCall(string toolName)
    {
        var name = string.IsNullOrWhiteSpace(toolName) ? "unknown" : toolName;
        Record(t => t.Actions.AddOrUpdate(name, 1, (_, c) => c + 1));
    }

    /// <summary>
    /// Records into the instance's figures and, in a turn or an MCP call of a tenant, into that tenant's: the turn and the
    /// MCP handler enter their tenant in the flow they serve (story 156).
    /// </summary>
    private void Record(Action<Tally> record)
    {
        record(_all);
        if (MentorTenantContext.Ambient is { } tenant)
            record(_tenants.GetOrAdd(tenant, static _ => new Tally()));
    }

    /// <summary>
    /// Records one model round-trip's usage against the given model id (roadmap #9 per-model dashboard).
    /// Called by <c>TokenUsageChatClient</c> (chat, reading <c>response.ModelId</c>) and by
    /// <c>MeteringEmbeddingGenerator</c> (embeddings). Latency/TTFB are optional. The call names no provider: it counts
    /// in the row of the one configured model with that id, as <see cref="MentorModelUsage.Provider"/> says.
    /// </summary>
    /// <param name="usageMeasured">
    /// <see langword="false"/> when the call reached the provider but never reported its token
    /// counts — a stream the user stopped. Such a call is still counted as a request (it was billed,
    /// input prompt included) and disclosed through
    /// <see cref="MentorModelUsage.RequestsWithoutUsage"/>, but it contributes nothing to the token
    /// totals: the numbers are unknown, and zero is a fabricated measurement, not a cautious one
    /// (BUG-032).
    /// </param>
    /// <param name="modelId">The model that served the call, as the provider reported it.</param>
    /// <param name="inputTokens">Input tokens of the call.</param>
    /// <param name="outputTokens">Output tokens of the call.</param>
    /// <param name="latencyMs">Duration of the whole call, when measured.</param>
    /// <param name="timeToFirstByteMs">Time to the first streamed byte, when measured.</param>
    public void RecordModelUsage(
        string? modelId, long inputTokens, long outputTokens,
        double? latencyMs = null, double? timeToFirstByteMs = null,
        bool usageMeasured = true)
        => RecordModelUsage(modelId, provider: null, inputTokens, outputTokens, latencyMs, timeToFirstByteMs, usageMeasured);

    /// <summary>
    /// <see cref="RecordModelUsage(string?, long, long, double?, double?, bool)"/> with the provider the serving client
    /// names (story 2183): the call counts in the row of its model id and that provider, by the rule of
    /// <see cref="KeyOf"/>.
    /// </summary>
    internal void RecordModelUsage(
        string? modelId, string? provider, long inputTokens, long outputTokens,
        double? latencyMs = null, double? timeToFirstByteMs = null,
        bool usageMeasured = true)
    {
        // Keep the global chat counters in sync for backward compat / other readers.
        _tokens.Record(inputTokens, outputTokens);

        var id = string.IsNullOrWhiteSpace(modelId) ? (ModelId ?? "unknown") : Canonicalise(modelId);
        var configured = ConfiguredModels();
        var key = KeyOf(id, provider, configured);
        var kind = Classify(key, configured);
        var bucket = ToBucketKey(DateTimeOffset.UtcNow);
        Record(tally => tally.AddUsage(key, kind, bucket, inputTokens, outputTokens, latencyMs, timeToFirstByteMs, usageMeasured));
    }

    /// <summary>
    /// Folds a provider-reported model id onto the id this application actually configured, when the
    /// two are the same model named at different precision.
    ///
    /// <para>
    /// A provider may answer with a dated build — <c>gpt-4.1-2025-04-14</c> for a deployment called
    /// <c>gpt-4.1</c> — and it may do so inconsistently: one live session reported nothing at all,
    /// the next reported the dated form, same endpoint and same API. Left alone the two forms become
    /// two rows: the configured model shows <b>0 requests</b>, the real traffic is classified
    /// <c>Other</c> so the cheap/strong split is lost, its cost is unknown because
    /// <see cref="MentorOptions.ModelPricing"/> is keyed on the deployment name — and the aggregate
    /// then totals a real, billed session at <b>€0,00</b> (BUG-034).
    /// </para>
    ///
    /// <para>
    /// <b>The rule is exact, and prefix matching would be a bug.</b> <c>gpt-4.1-mini</c> begins with
    /// <c>gpt-4.1</c> and folding it in would price a small model at a large one's rate —
    /// overstating, which is worse than reporting nothing. So only a trailing ISO date
    /// (<c>-YYYY-MM-DD</c>) is stripped, and only if what remains is a model this application
    /// already knows. Anything else is left exactly as the provider reported it: normalisation may
    /// redirect to something known, never invent a neighbour.
    /// </para>
    /// </summary>
    private string Canonicalise(string id)
    {
        if (IsKnown(id)) return id;

        var stripped = DateSuffix.Replace(id, string.Empty);
        return stripped.Length != id.Length && IsKnown(stripped) ? stripped : id;
    }

    /// <summary>An id this application configured, or priced — the only legitimate fold targets.</summary>
    private bool IsKnown(string id)
        => Eq(id, ModelId) || Eq(id, StrongModelId) || Eq(id, EmbeddingModelId)
        || (_options.ModelPricing?.ContainsKey(id) ?? false);

    private static readonly Regex DateSuffix =
        new(@"-\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// The kind of a row: the configured model with its id and its provider, cheap first, then strong and embedding;
    /// <c>Other</c> for anything else — a configured id that another client serves under another provider among them.
    /// </summary>
    private static MentorModelKind Classify(ModelKey key, Configured[] configured)
    {
        foreach (var model in configured)
            if (Eq(key.Id, model.Id) && SameProvider(key.Provider, model.Provider)) return model.Kind;
        return MentorModelKind.Other;
    }

    /// <summary>
    /// The row a call counts in (story 2183): its model id and the provider its client names. A call whose client
    /// names none counts in the row of the one configured model with that id, and takes its provider; with no such
    /// model, or two with different providers, in the row of the id alone, as before the provider was recorded. A row
    /// of a snapshot saved before then is placed by the same rule (<see cref="Seed"/>): without it the first restart
    /// after an update would show one model twice, the saved totals with no provider and the new ones with it.
    /// </summary>
    private static ModelKey KeyOf(string id, string? provider, Configured[] configured)
    {
        if (Named(provider) is { } named) return new(id, named);

        string? found = null;
        var models = 0;
        foreach (var model in configured)
        {
            if (!Eq(id, model.Id)) continue;
            if (models > 0 && SameProvider(found, model.Provider)) continue; // one model, configured twice
            found = model.Provider;
            models++;
        }
        return new(id, models == 1 ? found : null);
    }

    /// <summary>A configured model: its id, the provider its client names, and its kind (story 2183).</summary>
    private readonly record struct Configured(string? Id, string? Provider, MentorModelKind Kind);

    /// <summary>
    /// The configured models, cheap first. The id is the one set on this instance, else the client's; the provider is
    /// the client's, and only for the id the client reports: with an id set some other way — by hand, or from a saved
    /// snapshot — the client's provider is not that model's.
    /// </summary>
    private Configured[] ConfiguredModels()
    {
        var cheap = _options.ChatClient?.GetService<ChatClientMetadata>();
        var strong = _options.StrongChatClient?.GetService<ChatClientMetadata>();
        var embedding = _options.EmbeddingGenerator?.GetService(typeof(EmbeddingGeneratorMetadata)) as EmbeddingGeneratorMetadata;

        return
        [
            Of(ModelId, cheap?.DefaultModelId, cheap?.ProviderName, MentorModelKind.Cheap),
            Of(StrongModelId, strong?.DefaultModelId, strong?.ProviderName, MentorModelKind.Strong),
            Of(EmbeddingModelId, embedding?.DefaultModelId, embedding?.ProviderName, MentorModelKind.Embedding),
        ];

        static Configured Of(string? set, string? clientId, string? provider, MentorModelKind kind)
        {
            var id = string.IsNullOrWhiteSpace(set) ? clientId : set;
            return new(id, id is not null && Eq(id, clientId) ? Named(provider) : null, kind);
        }
    }

    private static bool Eq(string a, string? b) => b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameProvider(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>A provider's name, or <see langword="null"/> for none: a blank name says nothing.</summary>
    private static string? Named(string? provider) => string.IsNullOrWhiteSpace(provider) ? null : provider;

    /// <summary>
    /// Registers the configured cheap / strong / embedding model ids as zero-usage buckets so they
    /// appear (and are selectable) in the dashboard <b>before</b> they serve any traffic — e.g. the
    /// strong routing model when no turn has escalated to it yet. Idempotent and non-destructive:
    /// it never resets a bucket that already has live counters.
    /// </summary>
    /// <remarks>
    /// The ids are read straight from the configured clients' metadata (the orchestrator captures the
    /// same values, but the coordinator is built lazily on first chat — this keeps the dashboard
    /// correct even when it's opened before any conversation).
    /// </remarks>
    public void EnsureConfiguredModels()
    {
        ModelId          ??= _options.ChatClient?.GetService<ChatClientMetadata>()?.DefaultModelId;
        StrongModelId    ??= _options.StrongChatClient?.GetService<ChatClientMetadata>()?.DefaultModelId;
        EmbeddingModelId ??= (_options.EmbeddingGenerator?
            .GetService(typeof(EmbeddingGeneratorMetadata)) as EmbeddingGeneratorMetadata)?.DefaultModelId;

        EnsureRows(_all);
    }

    /// <summary>The configured models' rows in <paramref name="tally"/>, at zero until they serve traffic.</summary>
    private void EnsureRows(Tally tally)
    {
        // Each with the provider its client names (story 2183): the row its calls will count in.
        foreach (var model in ConfiguredModels())
        {
            if (string.IsNullOrWhiteSpace(model.Id)) continue;
            tally.Models.GetOrAdd(new ModelKey(model.Id, model.Provider), _ => new ModelBucket()).Kind = model.Kind;
        }
    }

    public MentorMetricsSnapshot GetSnapshot()
    {
        // Guarantee the configured models are present even if a store restore (Seed) cleared the map
        // after startup registration — so a never-used strong model still shows a (zero) row (#9/#11).
        EnsureConfiguredModels();
        return Snapshot(_all);
    }

    /// <inheritdoc/>
    public MentorMetricsSnapshot? GetSnapshot(string? tenant)
    {
        if (tenant is null) return GetSnapshot();

        // A tenant with no use yet shows the configured models at zero, as the instance does before its first turn.
        EnsureConfiguredModels();
        var tally = _tenants.TryGetValue(tenant, out var used) ? used : new Tally();
        EnsureRows(tally);
        return Snapshot(tally);
    }

    private MentorMetricsSnapshot Snapshot(Tally tally)
    {
        var cutoff = ToBucketKey(DateTimeOffset.UtcNow - _options.MetricsRetention);
        var pricing = _options.ModelPricing;

        var models = new List<MentorModelUsage>(tally.Models.Count);
        foreach (var (row, b) in tally.Models)
        {
            // Prune buckets older than the retention window.
            foreach (var key in b.Series.Keys)
                if (key < cutoff) b.Series.TryRemove(key, out _);

            var series = b.Series
                .OrderBy(kv => kv.Key)
                .Select(kv => new MentorUsagePoint
                {
                    Timestamp    = FromBucketKey(kv.Key),
                    InputTokens  = Interlocked.Read(ref kv.Value.Input),
                    OutputTokens = Interlocked.Read(ref kv.Value.Output),
                    RequestCount = Interlocked.Read(ref kv.Value.Requests),
                    AvgLatencyMs = kv.Value.LatencyCount > 0
                        ? (double)Interlocked.Read(ref kv.Value.LatencySumMs) / Interlocked.Read(ref kv.Value.LatencyCount)
                        : null,
                })
                .ToList();

            long input  = Interlocked.Read(ref b.Input);
            long output = Interlocked.Read(ref b.Output);

            decimal? inCost = null, outCost = null;
            // Priced by the id alone: a provider has no price of its own (story 2183).
            if (pricing is not null && pricing.TryGetValue(row.Id, out var price))
            {
                inCost  = input  / 1_000_000m * price.InputPer1M;
                outCost = output / 1_000_000m * price.OutputPer1M;
            }

            long latCount = Interlocked.Read(ref b.LatencyCount);
            long ttfbCount = Interlocked.Read(ref b.TtfbCount);

            models.Add(new MentorModelUsage
            {
                ModelId              = row.Id,
                Provider             = row.Provider,
                Kind                 = b.Kind,
                InputTokens          = input,
                OutputTokens         = output,
                RequestCount         = Interlocked.Read(ref b.Requests),
                RequestsWithoutUsage = Interlocked.Read(ref b.RequestsWithoutUsage),
                AvgLatencyMs         = latCount  > 0 ? (double)Interlocked.Read(ref b.LatencySumMs) / latCount  : null,
                AvgTimeToFirstByteMs = ttfbCount > 0 ? (double)Interlocked.Read(ref b.TtfbSumMs) / ttfbCount : null,
                InputCost            = inCost,
                OutputCost           = outCost,
                Series               = series,
            });
        }

        // Order for stable display: cheap, strong, embedding, then anything else.
        models.Sort((x, y) => x.Kind.CompareTo(y.Kind));

        // Aggregate fields (sum across all models) preserve the legacy top-line snapshot shape.
        long totalIn  = models.Sum(m => m.InputTokens);
        long totalOut = models.Sum(m => m.OutputTokens);
        long requests = models.Sum(m => m.RequestCount);

        decimal? aggIn  = models.Any(m => m.InputCost  is not null) ? models.Sum(m => m.InputCost  ?? 0) : null;
        decimal? aggOut = models.Any(m => m.OutputCost is not null) ? models.Sum(m => m.OutputCost ?? 0) : null;

        var topActions = tally.Actions
            .Select(kv => new MentorActionCount(kv.Key, kv.Value))
            .OrderByDescending(a => a.Count)
            .Take(10)
            .ToList();

        return new MentorMetricsSnapshot
        {
            TotalInputTokens    = totalIn,
            TotalOutputTokens   = totalOut,
            RequestCount        = requests,
            TurnCount           = Interlocked.Read(ref tally.Turns),
            ServedCount         = Interlocked.Read(ref tally.Served),
            ErrorCount          = Interlocked.Read(ref tally.Errors),
            GuardrailBlockCount = Interlocked.Read(ref tally.GuardrailBlocks),
            ModelId             = ModelId,
            InputCost           = aggIn,
            OutputCost          = aggOut,
            TopActions          = topActions,
            Models              = models,
            SeriesBucketMinutes = BucketMinutes,
            GeneratedAt         = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// Restores counters and per-model buckets from a persisted snapshot (roadmap #9 durable dashboard).
    /// Called once at startup by the persistence hosted service so totals continue across a restart.
    /// The instance's totals only: a tenant's figures start again from zero.
    /// </summary>
    public void Seed(MentorMetricsSnapshot snapshot)
    {
        _tokens.Seed(snapshot.TotalInputTokens, snapshot.TotalOutputTokens, snapshot.RequestCount);
        Interlocked.Exchange(ref _all.Turns, snapshot.TurnCount);
        Interlocked.Exchange(ref _all.Served, snapshot.ServedCount);
        Interlocked.Exchange(ref _all.Errors, snapshot.ErrorCount);
        Interlocked.Exchange(ref _all.GuardrailBlocks, snapshot.GuardrailBlockCount);

        _all.Actions.Clear();
        foreach (var a in snapshot.TopActions)
            _all.Actions[a.Action] = a.Count;

        _all.Models.Clear();
        // A row saved before the provider was recorded goes to the configured model's, by the rule of KeyOf (story 2183).
        var configured = ConfiguredModels();
        foreach (var m in snapshot.Models)
        {
            // Two saved rows can land on one key, one saved without the provider and one with it: they add up.
            var b = _all.Models.GetOrAdd(KeyOf(m.ModelId, m.Provider, configured), _ => new ModelBucket());
            b.Kind      = m.Kind;
            b.Input    += m.InputTokens;
            b.Output   += m.OutputTokens;
            b.Requests += m.RequestCount;
            foreach (var pt in m.Series)
            {
                var point = b.Series.GetOrAdd(ToBucketKey(pt.Timestamp), _ => new Point());
                point.Input    += pt.InputTokens;
                point.Output   += pt.OutputTokens;
                point.Requests += pt.RequestCount;
            }
        }

        if (snapshot.ModelId is { } model)
            ModelId ??= model;
    }

    /// <summary>Resets every counter: the instance's and every tenant's.</summary>
    public void Reset()
    {
        _tokens.Reset();
        _all.Clear();
        _tenants.Clear();
    }

    // Hourly bucket key = whole hours since the Unix epoch (UTC), so buckets align across models.
    private static long ToBucketKey(DateTimeOffset when) => when.ToUnixTimeSeconds() / (BucketMinutes * 60);
    private static DateTimeOffset FromBucketKey(long key) => DateTimeOffset.FromUnixTimeSeconds(key * BucketMinutes * 60);

    /// <summary>The figures of the instance, or of one tenant.</summary>
    private sealed class Tally
    {
        public long Turns;
        public long Served;
        public long Errors;
        public long GuardrailBlocks;
        public readonly ConcurrentDictionary<string, long> Actions = new(StringComparer.OrdinalIgnoreCase);

        // Per-model usage buckets, keyed by model id and provider (story 2183).
        public readonly ConcurrentDictionary<ModelKey, ModelBucket> Models = new(ModelKey.Comparer);

        public void AddUsage(ModelKey key, MentorModelKind kind, long bucket, long inputTokens, long outputTokens,
            double? latencyMs, double? timeToFirstByteMs, bool usageMeasured)
        {
            var b = Models.GetOrAdd(key, _ => new ModelBucket());
            b.Kind = kind;

            Interlocked.Add(ref b.Input, inputTokens);
            Interlocked.Add(ref b.Output, outputTokens);
            Interlocked.Increment(ref b.Requests);
            if (!usageMeasured) Interlocked.Increment(ref b.RequestsWithoutUsage);
            if (latencyMs is { } l)
            {
                Interlocked.Add(ref b.LatencySumMs, (long)l);
                Interlocked.Increment(ref b.LatencyCount);
            }
            if (timeToFirstByteMs is { } t)
            {
                Interlocked.Add(ref b.TtfbSumMs, (long)t);
                Interlocked.Increment(ref b.TtfbCount);
            }

            var p = b.Series.GetOrAdd(bucket, _ => new Point());
            Interlocked.Add(ref p.Input, inputTokens);
            Interlocked.Add(ref p.Output, outputTokens);
            Interlocked.Increment(ref p.Requests);
            if (latencyMs is { } l2)
            {
                Interlocked.Add(ref p.LatencySumMs, (long)l2);
                Interlocked.Increment(ref p.LatencyCount);
            }
        }

        public void Clear()
        {
            Interlocked.Exchange(ref Turns, 0);
            Interlocked.Exchange(ref Served, 0);
            Interlocked.Exchange(ref Errors, 0);
            Interlocked.Exchange(ref GuardrailBlocks, 0);
            Actions.Clear();
            Models.Clear();
        }
    }

    /// <summary>
    /// A row's key: the model id and the provider its client names, or <see langword="null"/> for none (story 2183).
    /// Neither is case-sensitive, as the id alone was not.
    /// </summary>
    private readonly record struct ModelKey(string Id, string? Provider)
    {
        public static readonly IEqualityComparer<ModelKey> Comparer = new KeyComparer();

        private sealed class KeyComparer : IEqualityComparer<ModelKey>
        {
            public bool Equals(ModelKey x, ModelKey y)
                => string.Equals(x.Id, y.Id, StringComparison.OrdinalIgnoreCase) && SameProvider(x.Provider, y.Provider);

            public int GetHashCode(ModelKey key)
                => HashCode.Combine(
                    StringComparer.OrdinalIgnoreCase.GetHashCode(key.Id),
                    key.Provider is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(key.Provider));
        }
    }

    private sealed class ModelBucket
    {
        public long Input;
        public long Output;
        public long Requests;
        public long LatencySumMs;
        public long LatencyCount;
        public long TtfbSumMs;
        public long TtfbCount;

        /// <summary>Requests that reached the provider but never reported usage — see BUG-032.</summary>
        public long RequestsWithoutUsage;

        public MentorModelKind Kind;
        public readonly ConcurrentDictionary<long, Point> Series = new();
    }

    private sealed class Point
    {
        public long Input;
        public long Output;
        public long Requests;
        public long LatencySumMs;
        public long LatencyCount;
    }
}
