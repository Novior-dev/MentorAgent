using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Novior.MentorAgent.Tests.Providers;

/// <summary>
/// 749 (1293) — what a provider answered to the requests of one scenario, recorded once with the real provider and
/// replayed at every build by <see cref="RecordedHttpHandler"/>, which sits in the HTTP client of the provider's own SDK:
/// what is replayed is the provider's wire, and what reads it is the real <c>IChatClient</c> adapter, with its
/// serialization, its tool calls and its streaming.
///
/// <para>
/// One file per provider and scenario, under <c>Providers/Recordings/&lt;provider&gt;/&lt;scenario&gt;.json</c>. A request
/// is found by <see cref="RequestKey"/>: its method, its path and its body, normalized. Nothing of the request's headers
/// or query is kept, so no key can be written; the response keeps its status, its content type and its body, as text,
/// a stream's events included.
/// </para>
/// </summary>
internal sealed class ProviderRecording
{
    public string Provider { get; set; } = "";
    public string Scenario { get; set; } = "";
    public string? Model { get; set; }
    public List<Exchange> Exchanges { get; set; } = [];

    /// <summary>One request and what the provider answered.</summary>
    internal sealed class Exchange
    {
        public string Method { get; set; } = "";
        public string Path { get; set; } = "";
        public string Key { get; set; } = "";

        /// <summary>The request's body, normalized: kept to read what a replay that finds no answer sent differently.</summary>
        public JsonNode? Request { get; set; }

        public int Status { get; set; }
        public string? ContentType { get; set; }
        public string Body { get; set; } = "";
    }

    // Relaxed escaping: a recording is read by people, never put in a page, and a quote written as " would hide
    // the start of a key from the patterns below (the 2 of " is a word character).
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The folder of the recordings, in the source tree: recording writes there, the replay reads there.</summary>
    internal static string Folder => Path.Combine(Docs.RepoFiles.Root, "Novior.MentorAgent.Tests", "Providers", "Recordings");

    internal static string FileOf(string provider, string scenario) => Path.Combine(Folder, provider, scenario + ".json");

    internal static ProviderRecording Load(string file) => JsonSerializer.Deserialize<ProviderRecording>(File.ReadAllText(file), Json)
                                                           ?? throw new InvalidDataException($"{file} holds no recording");

    /// <summary>Writes the recording with CRLF line endings, the repository's, and refuses one that holds a secret.</summary>
    internal void Save(string file)
    {
        var text = JsonSerializer.Serialize(this, Json).Replace("\r\n", "\n").Replace("\n", "\r\n");
        // The written text and, before any escaping, what each exchange holds.
        var secrets = Exchanges.SelectMany(e => new[] { e.Path, e.Body, e.Request?.ToJsonString(Json) ?? "" })
            .Append(text).SelectMany(Secrets).Distinct().ToList();
        if (secrets.Count > 0)
            throw new InvalidOperationException($"Not written: the recording of {Provider}/{Scenario} holds {string.Join(", ", secrets)}.");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text + "\r\n");
    }

    // ── What a recording must never hold ───────────────────────────────────────────

    private static readonly (string What, Regex Pattern)[] SecretPatterns =
    [
        ("an authorization header", new Regex(@"(?i)\bauthorization\b")),
        ("an x-api-key header", new Regex(@"(?i)\bx-api-key\b")),
        ("an x-goog-api-key header", new Regex(@"(?i)\bx-goog-api-key\b")),
        ("a key in a query", new Regex(@"(?i)[?&]key=")),
        ("an Anthropic or OpenAI key", new Regex(@"\bsk-(?:ant-)?[A-Za-z0-9_\-]{20,}")),
        ("a Google key", new Regex(@"\bAIza[0-9A-Za-z_\-]{30,}")),
        ("a bearer token", new Regex(@"(?i)\bbearer\s+[A-Za-z0-9._\-]{16,}")),
    ];

    /// <summary>What in <paramref name="text"/> looks like a secret: a key's header, a key in a query, a key's shape.</summary>
    internal static List<string> Secrets(string text)
        => [.. SecretPatterns.Where(p => p.Pattern.IsMatch(text)).Select(p => p.What)];
}

/// <summary>
/// How a request is found in a recording: method, path and the body normalized — its objects' keys in order, and what
/// changes from one run to the next replaced by a placeholder (the date and time the application context gives the
/// model). The same scenario run again finds the same answers.
/// </summary>
internal static class RequestKey
{
    private static readonly Regex Now = new(@"Current date/time: [^\r\n]*");

    internal static JsonNode? Normalize(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return JsonValue.Create(Steady(body));
        }
        return Canonical(node);
    }

    internal static string Of(string method, string path, JsonNode? normalized)
    {
        var text = method + " " + path + "\n" + (normalized?.ToJsonString() ?? "");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }

    private static string Steady(string text) => Now.Replace(text, "Current date/time: <now>");

    private static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal)
                                        .Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Canonical)]),
        JsonValue v when v.TryGetValue<string>(out var s) => JsonValue.Create(Steady(s)),
        null => null,
        _ => node.DeepClone(),
    };
}
