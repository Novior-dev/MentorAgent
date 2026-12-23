using System.Reflection;
using System.Text.Json;


using Novior.MentorAgent.Abstractions.Core;

namespace Novior.MentorAgent.Core;

/// <summary>
/// Implementation of <see cref="IMentorPageContext"/>.
///
/// Scoped � one instance per circuit/user in Blazor Server,
/// one instance per tab in Blazor WASM.
///
/// Thread-safety: pages write on the Blazor UI thread,
/// AppContextProvider reads on the AI thread. We use a lock for safety.
/// </summary>
internal sealed class MentorPageContext(MentorPageActionTrace? trace = null) : IMentorPageContext
{
    private readonly Lock _lock = new();

    private string? _pageName;
    private TaskCompletionSource<bool> _readyTcs = new();

    // Each entry remembers the page that registered it, so that Clear(pageName) removes only that page's (BUG-192).
    private readonly Dictionary<string, PageEntry<object?>> _data = new();
    private readonly Dictionary<string, PageEntry<UIActionRegistration>> _actions = new();

    // -- IMentorPageContext � Write (called by pages) -------------------------

    public IMentorPageContext SetPageName(string pageName)
    {
        lock (_lock) _pageName = pageName;
        return this;
    }

    public IMentorPageContext Set(string key, object? value)
    {
        lock (_lock) _data[key] = new(_pageName, value);
        return this;
    }

    public IMentorPageContext Remove(string key)
    {
        lock (_lock) _data.Remove(key);
        return this;
    }

    public void Clear()
    {
        lock (_lock) ClearAll();
    }

    public void Clear(string pageName)
    {
        lock (_lock)
        {
            // Still the current page: nobody has taken the context over, so it all goes, the ready signal too.
            if (string.Equals(_pageName, pageName, StringComparison.Ordinal))
            {
                ClearAll();
                return;
            }

            // The next page has set its name: Blazor disposes the previous page after initializing the next one,
            // so its name, its entries and its SignalReady stay, and only the previous page's entries go.
            RemovePage(_data, pageName);
            RemovePage(_actions, pageName);
        }
    }

    private void ClearAll()
    {
        _pageName = null;
        _data.Clear();
        _actions.Clear();
        // Replace TCS inside the lock so that SignalReady() and
        // WaitForPageReadyAsync() always capture a consistent reference.
        _readyTcs = new TaskCompletionSource<bool>();
    }

    private static void RemovePage<T>(Dictionary<string, PageEntry<T>> entries, string pageName)
    {
        foreach (var (key, entry) in entries)
            if (string.Equals(entry.PageName, pageName, StringComparison.Ordinal))
                entries.Remove(key);
    }

    public IMentorPageContext RegisterUIAction(
        string actionName,
        string description,
        Action<object?> handler)
        => Add(new UIActionRegistration(actionName, description, handler));

    public IMentorPageContext RegisterUIAction<TParam>(
        string actionName,
        string description,
        Action<TParam> handler,
        string? parameterHint = null)
        => Add(new UIActionRegistration(
                actionName, description,
                Handler: _ => { },          // legacy slot unused — HandlerAsync takes priority
                HandlerAsync: p =>
                {
                    handler(DeserializeParam<TParam>(p));
                    return Task.CompletedTask;
                },
                ParameterHint: parameterHint ?? MentorParameterHint.For(typeof(TParam))));

    public IMentorPageContext RegisterUIActionAsync(
        string actionName,
        string description,
        Func<object?, Task> handler,
        string? parameterHint = null)
        => Add(new UIActionRegistration(
                actionName, description,
                Handler: _ => { },
                HandlerAsync: handler,
                ParameterHint: parameterHint));

    public IMentorPageContext RegisterUIActionAsync<TParam>(
        string actionName,
        string description,
        Func<TParam, Task> handler,
        string? parameterHint = null)
        => Add(new UIActionRegistration(
                actionName, description,
                Handler: _ => { },
                HandlerAsync: p => handler(DeserializeParam<TParam>(p)),
                ParameterHint: parameterHint ?? MentorParameterHint.For(typeof(TParam))));

    private MentorPageContext Add(UIActionRegistration registration)
    {
        string? page;
        lock (_lock)
        {
            page = _pageName;
            _actions[registration.ActionName] = new(page, registration);
        }

        // Story 1288, slice C — the trace of the process keeps the name only, never the description or the handler.
        trace?.Record(page, registration.ActionName);
        return this;
    }

    public IMentorPageContext UnregisterUIAction(string actionName)
    {
        lock (_lock) _actions.Remove(actionName);
        return this;
    }

    // -- Helpers ---------------------------------------------------------------

    /// <summary>
    /// Deserializes a raw <c>object?</c> (typically a <see cref="JsonElement"/> coming
    /// from the AI tool call) to a strongly-typed value.
    ///
    /// Uses <c>PropertyNameCaseInsensitive = true</c> so that AI-generated camelCase JSON
    /// (e.g. <c>{"customerId":3}</c>) maps correctly to PascalCase .NET properties
    /// (e.g. <c>CustomerId</c>).
    /// </summary>
    private static readonly JsonSerializerOptions _deserializeOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static T DeserializeParam<T>(object? param)
    {
        if (param is JsonElement je)
        {
            return JsonSerializer.Deserialize<T>(je.GetRawText(), _deserializeOptions)
                   ?? throw new InvalidOperationException(
                       $"The AI passed a null JSON value; expected {typeof(T).Name}.");
        }
        if (param is T direct) return direct;
        if (param is null) return default!;
        // Fallback for boxed primitives (e.g. object boxing of long/double)
        return (T)Convert.ChangeType(param, typeof(T));
    }

    /// <summary>
    /// Takes the ready signal back. <c>navigate_to</c> calls it before it asks for another page, so that only that
    /// page's <see cref="SignalReady"/> ends its wait: the page being left signalled when it opened (BUG-194).
    /// </summary>
    internal void TakeReadySignalBack()
    {
        lock (_lock) _readyTcs = new TaskCompletionSource<bool>();
    }

    /// <summary>
    /// Takes the UI actions of the page now shown back (page.left-not-offered). <c>navigate_to</c>, and an action that
    /// opens another page, call it before they ask for the navigation: Blazor disposes the page being left, which
    /// clears its actions, only after the next page has initialized, and a request of the run in between would still
    /// offer them, and run one on a page that is going away. The next page registers its own when it opens. The
    /// page's context data stays until its <c>Dispose</c>, as before.
    /// </summary>
    internal void TakeUIActionsBack()
    {
        lock (_lock) _actions.Clear();
    }

    private bool _fromClient;
    private string? _clientPath;

    /// <summary>
    /// BUG-276 — this context is the snapshot of a client's page, applied by the hub before the turn: the page runs on
    /// the other end of the connection, and <paramref name="path"/> is the one the client says it shows, when it says
    /// one. <c>navigate_to</c> takes the actions back on the hub too; the next turn brings the client's next snapshot.
    /// </summary>
    internal void ShownByClient(string? path)
    {
        lock (_lock) { _fromClient = true; _clientPath = path; }
    }

    /// <summary>
    /// BUG-276 — whether the hub applied a client's snapshot here, and the path that client shows: null when it does
    /// not say, as a client that runs no recipe.
    /// </summary>
    internal (bool FromClient, string? Path) ClientPage
    {
        get { lock (_lock) return (_fromClient, _clientPath); }
    }

    /// <summary>
    /// Story 1790 — the rule of a front end's tool that the turn does not offer, because a tool it already offers has
    /// its name: an action of the application, one of MentorAgent's own such as <c>navigate_to</c>, an MCP tool.
    /// </summary>
    internal const string FrontEndNameTaken = "agui.tool-name-taken";

    private bool _frontEnd;

    /// <summary>
    /// Story 1790 — this context is the page of an AG-UI run whose actions are the tools a front end declared, read again
    /// at every run. The page runs in the client, as on the hub (BUG-276): <c>navigate_to</c>, and an action that opens
    /// another page, take its actions back, and the client's next run brings those of the page it shows.
    /// </summary>
    internal void ShownByFrontEnd()
    {
        lock (_lock) { _fromClient = true; _clientPath = null; _frontEnd = true; }
    }

    /// <summary>Story 1790 — whether the actions here are a front end's tools (<see cref="ShownByFrontEnd"/>).</summary>
    internal bool FromFrontEnd
    {
        get { lock (_lock) return _frontEnd; }
    }

    /// <summary>
    /// Story 1790 — writes down in the trace of the pages that <paramref name="rule"/> left the action
    /// <paramref name="actionName"/> of the page now shown out. True only when the rejection is new, so that it is said once.
    /// </summary>
    internal bool Reject(string actionName, string rule) => trace?.Reject(PageName, actionName, rule) ?? false;

    public IMentorPageContext SignalReady()
    {
        // Capture reference inside the lock so we signal the right TCS even
        // if Clear() replaces _readyTcs concurrently on another thread.
        TaskCompletionSource<bool> tcs;
        lock (_lock) { tcs = _readyTcs; }
        tcs.TrySetResult(true);
        return this;
    }

    public async Task<bool> WaitForPageReadyAsync(int timeoutMs = 2000, CancellationToken ct = default)
    {
        // Capture reference inside the lock so we await the right TCS even
        // if Clear() replaces _readyTcs between our read and the await.
        TaskCompletionSource<bool> tcs;
        lock (_lock) { tcs = _readyTcs; }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            return await tcs.Task.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return false; // timeout � the page did not call SignalReady
        }
    }

    // -- IMentorPageContext � Read (called by AppContextProvider / Orchestrator) -

    public string? PageName
    {
        get { lock (_lock) return _pageName; }
    }

    public IReadOnlyDictionary<string, object?> ContextData
    {
        get { lock (_lock) return _data.ToDictionary(e => e.Key, e => e.Value.Value); }
    }

    public IReadOnlyDictionary<string, UIActionRegistration> UIActions
    {
        get { lock (_lock) return _actions.ToDictionary(e => e.Key, e => e.Value.Value); }
    }

    /// <summary>An entry and the name of the page that registered it.</summary>
    private readonly record struct PageEntry<T>(string? PageName, T Value);
}