using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Novior.MentorAgent.Tests.Providers;

/// <summary>
/// 749 (1293) — the HTTP handler in the client of a provider's SDK: it replays a <see cref="ProviderRecording"/>, or,
/// only when recording, sends the request to the provider and writes down what came back.
///
/// <para>
/// <b>Replay</b>, the default and the only mode of the gate: a request is answered from the recording, found by
/// <see cref="RequestKey"/>; two requests with the same key take the recorded answers in order. A request the recording
/// does not hold fails with <see cref="RecordingMissingException"/>, which says how to record it. Nothing goes to the
/// network: the replay's inner handler throws if it is ever called.
/// </para>
///
/// <para>
/// <b>Recording</b>, with <c>MENTORAGENT_RECORD=1</c>, which the user's script sets with the provider's key in the
/// environment: the request goes to <paramref name="network"/>, the provider, and its answer is read whole, written down
/// and handed back. <see cref="Save"/> writes the file, which keeps no header and no query.
/// </para>
/// </summary>
internal sealed class RecordedHttpHandler : DelegatingHandler
{
    internal const string RecordVariable = "MENTORAGENT_RECORD";

    /// <summary>Whether this run records: <c>MENTORAGENT_RECORD=1</c>.</summary>
    internal static bool RecordingRun => Environment.GetEnvironmentVariable(RecordVariable) == "1";

    /// <summary>The providers a recording run records, comma-separated; unset, all of them. The others replay.</summary>
    internal const string ProvidersVariable = "MENTORAGENT_RECORD_PROVIDERS";

    /// <summary>Whether this run records <paramref name="provider"/>.</summary>
    internal static bool Records(string provider)
        => RecordingRun
           && (Environment.GetEnvironmentVariable(ProvidersVariable) is not { Length: > 0 } list
               || list.Split(',', StringSplitOptions.TrimEntries).Contains(provider, StringComparer.OrdinalIgnoreCase));

    private readonly string _file;
    private readonly bool _record;
    private readonly ProviderRecording _recording;
    private readonly HashSet<int> _used = [];

    /// <param name="record">True to record: requests go to <paramref name="network"/>.</param>
    /// <param name="network">The provider, when recording; a test's own fake, to try the recording without a key.</param>
    internal RecordedHttpHandler(string file, string provider, string scenario, string? model, bool record,
        HttpMessageHandler? network = null)
        : base(record ? network ?? new HttpClientHandler() : new NoNetwork())
    {
        _file = file;
        _record = record;
        _recording = !record && File.Exists(file)
            ? ProviderRecording.Load(file)
            : new ProviderRecording { Provider = provider, Scenario = scenario, Model = model };
    }

    /// <summary>The requests answered so far, in order: what a test may check of the wire.</summary>
    internal List<ProviderRecording.Exchange> Answered { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string? body = null;
        if (request.Content is not null)
        {
            var bytes = await request.Content.ReadAsByteArrayAsync(ct);
            body = Encoding.UTF8.GetString(bytes);
            // Read once here: the request that goes on carries the same bytes and headers.
            var copy = new ByteArrayContent(bytes);
            foreach (var header in request.Content.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            request.Content = copy;
        }

        var normalized = RequestKey.Normalize(body);
        var method = request.Method.Method;
        var path = request.RequestUri!.AbsolutePath;
        var key = RequestKey.Of(method, path, normalized);

        ProviderRecording.Exchange exchange;
        if (_record)
        {
            using var response = await base.SendAsync(request, ct);
            exchange = new ProviderRecording.Exchange
            {
                Method = method, Path = path, Key = key, Request = normalized,
                Status = (int)response.StatusCode,
                ContentType = response.Content.Headers.ContentType?.ToString(),
                Body = await response.Content.ReadAsStringAsync(ct),
            };
            lock (_recording) _recording.Exchanges.Add(exchange);
        }
        else
        {
            lock (_recording)
            {
                var index = -1;
                for (var i = 0; i < _recording.Exchanges.Count && index < 0; i++)
                    if (_recording.Exchanges[i].Key == key && !_used.Contains(i)) index = i;
                if (index < 0) throw new RecordingMissingException(_recording, method, path, key, _file);
                _used.Add(index);
                exchange = _recording.Exchanges[index];
            }
        }

        lock (Answered) Answered.Add(exchange);
        var content = new StringContent(exchange.Body, Encoding.UTF8);
        if (exchange.ContentType is not null) content.Headers.ContentType = MediaTypeHeaderValue.Parse(exchange.ContentType);
        return new HttpResponseMessage((HttpStatusCode)exchange.Status) { RequestMessage = request, Content = content };
    }

    /// <summary>Writes the recording, when this handler recorded; a replay writes nothing.</summary>
    internal void Save()
    {
        if (_record) _recording.Save(_file);
    }

    /// <summary>The inner handler of a replay: reaching it would be going to the network.</summary>
    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException($"A replay tried to reach the network: {request.Method} {request.RequestUri}.");
    }
}

/// <summary>A request the recording does not hold: the replay never goes to the provider instead.</summary>
internal sealed class RecordingMissingException(ProviderRecording recording, string method, string path, string key, string file)
    : Exception(
        $"No recorded answer for {method} {path} (request {key}) in {recording.Provider}/{recording.Scenario} ({file}). " +
        (recording.Exchanges.Count == 0
            ? "The scenario has not been recorded. "
            : $"The recording holds {recording.Exchanges.Count(e => e.Path == path)} request(s) on that path, none with this " +
              "body: the request changed since it was recorded. ") +
        "Record it again with the user's script, strumenti/registra-749.ps1 (MENTORAGENT_RECORD=1 and the provider's key " +
        "in the environment). A replay never goes to the network.");
