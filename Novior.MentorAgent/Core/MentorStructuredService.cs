using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Middleware;
using Novior.MentorAgent.Options;
using Microsoft.Extensions.Options;

namespace Novior.MentorAgent.Core;

/// <summary>
/// Default <see cref="IMentorStructured"/> implementation (roadmap #12). Uses the configured
/// <c>ChatClient</c>'s structured-output support (<c>GetResponseAsync&lt;T&gt;</c>) — the JSON schema
/// is derived from the requested type <c>T</c> and the response is deserialized back to it.
/// </summary>
public sealed class MentorStructuredService : IMentorStructured
{
    private readonly MentorOptions _options;
    private readonly ILogger<MentorStructuredService> _logger;

    /// <summary>The services the calls are metered with; <see langword="null"/> when the host built this class itself.</summary>
    private readonly IServiceProvider? _services;
    private IChatClient? _metered;

    /// <summary>What these calls are for, on the dashboard, to the observers and on their spans.</summary>
    private static readonly ModelCallAttribution Calls = ModelCallAttribution.Check(MentorModelCallPurpose.Other);

    public MentorStructuredService(IOptions<MentorOptions> options, ILogger<MentorStructuredService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// The one <c>AddMentorAgent</c> registers. Its calls go through the metering client, as every other call MentorAgent
    /// makes: counted on the dashboard under their model, and handed to the action observers, outside any session
    /// (<see cref="MentorModelCallPurpose.Other"/>). They went to the raw client, and the tour's were billed and counted
    /// nowhere (BUG-315).
    /// </summary>
    internal MentorStructuredService(IOptions<MentorOptions> options, ILogger<MentorStructuredService> logger, IServiceProvider services)
        : this(options, logger) => _services = services;

    public async Task<T?> GenerateAsync<T>(string prompt, string? instructions = null, CancellationToken ct = default)
    {
        if (_options.ChatClient is not { } raw)
        {
            _logger.LogWarning("[MentorAgent] Structured output requires a ChatClient (Path A) — returning default.");
            return default;
        }
        var chatClient = Metered(raw);

        var messages = new List<ChatMessage>();
        if (!string.IsNullOrWhiteSpace(instructions))
            messages.Add(new ChatMessage(ChatRole.System, instructions));
        messages.Add(new ChatMessage(ChatRole.User, prompt));

        try
        {
            var response = await chatClient.GetResponseAsync<T>(messages, cancellationToken: ct);
            return response.TryGetResult(out var result) ? result : default;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MentorAgent] Structured output generation failed — returning default.");
            return default;
        }
    }

    private IChatClient Metered(IChatClient raw)
    {
        if (_services is null) return raw;
        return _metered ??= new TokenUsageChatClient(
            ModelCallSpanTags.Traced(raw, Calls, _options),
            _services.GetRequiredService<MentorTokenUsage>(),
            _services.GetRequiredService<MentorMetrics>(),
            _services.GetRequiredService<ILoggerFactory>().CreateLogger<TokenUsageChatClient>(),
            session: null,
            new ModelCallReporter(_services.GetRequiredService<MentorActionDecisions>()), Calls);
    }
}
