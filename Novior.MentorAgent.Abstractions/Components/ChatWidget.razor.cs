using System.Reflection;
using Novior.MentorAgent.Abstractions.Core;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Novior.MentorAgent.Abstractions.Components;

public partial class ChatWidget : IDisposable
{
    /// <summary>
    /// The <c>?v=</c> on the stylesheet and script links: this assembly's informational version, that is
    /// the package version plus the commit it was built from (BUG-209). Neither file is fingerprinted,
    /// and a host serving them as classic static files sends no <c>Cache-Control</c>, so a browser may
    /// reuse its copy without asking. A number bumped by hand stayed <c>?v=10</c> from the first release
    /// on, and an upgraded visitor got the previous release's CSS and JS.
    /// </summary>
    internal static string AssetVersion { get; } =
        typeof(ChatWidget).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(ChatWidget).Assembly.GetName().Version?.ToString(3)
        ?? "0";

    /// <summary>
    /// Optional custom renderer for generative cards (#14 L2). When set it replaces
    /// <c>MentorCardView</c> for <b>every</b> card, so switch on <c>card.Kind</c> inside it and fall
    /// back to <c>&lt;MentorCardView /&gt;</c> for the kinds you do not handle:
    /// <code>
    /// &lt;ChatWidget&gt;
    ///     &lt;CardTemplate Context="card"&gt;
    ///         @if (card.Kind == "order") { &lt;OrderCard Card="card" /&gt; }
    ///         else                       { &lt;MentorCardView Card="card" /&gt; }
    ///     &lt;/CardTemplate&gt;
    /// &lt;/ChatWidget&gt;
    /// </code>
    /// </summary>
    [Parameter] public RenderFragment<MentorCard>? CardTemplate { get; set; }

    /// <summary>
    /// The language of this widget, for this page: its texts, the voice, the tour, and every turn it sends,
    /// which the assistant answers in. <see langword="null"/> (the default) means <c>MentorOptions.Language</c>.
    /// Bind it to the page's language and the widget follows a change at once, keeping the conversation:
    /// <code>&lt;ChatWidget Language="@_language" /&gt;</code>
    /// </summary>
    [Parameter] public MentorLanguage? Language { get; set; }

    /// <summary>
    /// This page's greeting, shown when the conversation is empty, in place of <c>MentorOptions.WelcomeMessage</c>:
    /// HTML, shown as written, so it can carry a link. Set it with <see cref="Language"/> to greet each language in
    /// its own words. <see langword="null"/> or blank (the default) means the application's greeting, and without one
    /// the widget's own, in the widget's language.
    /// <code>&lt;ChatWidget Language="@_language" WelcomeMessage="@_greetings[_language]" /&gt;</code>
    /// </summary>
    [Parameter] public string? WelcomeMessage { get; set; }

    /// <summary>The name the widget's localizer cascades under, to the components inside it.</summary>
    internal const string LocalizerCascade = "Novior.MentorAgent.WidgetLocalizer";

    /// <summary>The cascade that makes the message field inert while the tour is open (BUG-262).</summary>
    internal const string InertCascade = "Novior.MentorAgent.WidgetInert";

    // The localizer of Language, made again only when Language changes; null without one.
    private MentorLocalizer? _pageLocalizer;

    /// <summary>The widget's texts: in <see cref="Language"/> when it is set, else in the application's language.</summary>
    private MentorLocalizer L => _pageLocalizer ?? ApplicationL;

    protected override void OnParametersSet()
    {
        if (Language is not { } language) _pageLocalizer = null;
        else if (_pageLocalizer?.Language != language) _pageLocalizer = new MentorLocalizer(language);
    }

    /// <summary>
    /// An open tour follows a change of <see cref="Language"/> at once, on the step it is at; a closed one is fetched
    /// again when it is replayed. An open tour used to keep the steps of the language it opened in (BUG-228).
    /// </summary>
    protected override async Task OnParametersSetAsync()
    {
        if (!_tourOpen || _tourLanguage == Language || Services.GetService(typeof(IMentorTour)) is not IMentorTour tour) return;

        var language = Language;
        try
        {
            var steps = await tour.GetStepsAsync(language);
            // A later switch is fetching its own steps, or this language has none: what is shown stays.
            if (Language != language || steps.Count == 0) return;

            // The step shown is the tour's own: OnboardingTour keeps it within the new steps.
            _tourSteps = steps;
            _tourLanguage = language;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[MentorAgent:UI] The onboarding tour could not be fetched in the new language.");
        }
    }

    [Inject] private IMentorOrchestrator        Orchestrator { get; set; } = default!;
    [Inject] private IMentorStateService        State        { get; set; } = default!;
    [Inject] private IJSRuntime                 JS           { get; set; } = default!;
    [Inject] private NavigationManager          Nav          { get; set; } = default!;
    [Inject] private ILogger<ChatWidget>        Logger       { get; set; } = default!;
    // #18 — optional: a host that never enabled the tour has no IMentorTour registered, and the
    // widget must still work. Resolved through the provider so a missing registration is a null,
    // not a startup crash.
    [Inject] private IServiceProvider           Services     { get; set; } = default!;

    // â”€â”€ State â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    private bool _open            = false;
    // BUG-283: MentorAgent.followKeyboard asked, once, the first time the panel opens.
    private bool _followingKeyboard;
    private bool _busy            = false;
    private bool _mcpDetailOpen   = false;
    private bool _a2aDetailOpen   = false;
    private bool _hostedDetailOpen = false;
    private int  _unread          = 0;

    // ── Hosted tools (#15) — provider-side tools declared to the model ─────────
    // Static configuration, not a live connection: unlike MCP there is nothing to connect to, so
    // the badge simply lists what the server declared.

    /// <summary>
    /// What the server said it actually enabled, once it has said it. Hosted tools live entirely on
    /// the server, so on a detached client the local options are only a guess — and a guess that
    /// drifts the moment the server's configuration changes. <see langword="null"/> until the
    /// declaration arrives (and forever in-process, where the options already hold the truth).
    /// </summary>
    private MentorHostedTools? _declaredHostedTools;

    private IReadOnlyList<MentorHostedTools> ActiveHostedTools
    {
        get
        {
            var configured = _declaredHostedTools ?? Options.Value.HostedTools;
            var list = new List<MentorHostedTools>(5);
            if (configured.HasFlag(MentorHostedTools.WebSearch))       list.Add(MentorHostedTools.WebSearch);
            if (configured.HasFlag(MentorHostedTools.CodeInterpreter)) list.Add(MentorHostedTools.CodeInterpreter);
            if (configured.HasFlag(MentorHostedTools.FileSearch))      list.Add(MentorHostedTools.FileSearch);
            if (configured.HasFlag(MentorHostedTools.ImageGeneration)) list.Add(MentorHostedTools.ImageGeneration);
            if (configured.HasFlag(MentorHostedTools.HostedMcp))       list.Add(MentorHostedTools.HostedMcp);
            return list;
        }
    }

    private string HostedToolLabel(MentorHostedTools tool) => tool switch
    {
        MentorHostedTools.WebSearch       => L.Get("hosted.websearch"),
        MentorHostedTools.CodeInterpreter => L.Get("hosted.code"),
        MentorHostedTools.FileSearch      => L.Get("hosted.filesearch"),
        MentorHostedTools.ImageGeneration => L.Get("hosted.imagegen"),
        MentorHostedTools.HostedMcp       => L.Get("hosted.mcp"),
        _                                 => tool.ToString(),
    };

    // ── MCP pill helpers — computed for the inlined badge in ChatWidget.razor ──
    private string McpPillClass
    {
        get
        {
            var total  = _mcpServerStatus.Count;
            var online = _mcpServerStatus.Count(kv => kv.Value == true);
            var conn   = total == 0 || _mcpServerStatus.Any(kv => kv.Value == null);
            var allOk  = total > 0 && online == total;
            var anyOk  = online > 0;
            return conn  ? "bm-mcp-pill--connecting"
                 : allOk ? "bm-mcp-pill--online"
                 : anyOk ? "bm-mcp-pill--warn"
                         : "bm-mcp-pill--offline";
        }
    }

    private string McpPillLabel
    {
        get
        {
            var total  = _mcpServerStatus.Count;
            var online = _mcpServerStatus.Count(kv => kv.Value == true);
            return total == 0 ? "MCP"
                 : total == 1 ? _mcpServerStatus.Keys.First()
                              : $"{online}/{total}";
        }
    }

    private string McpPillTitle
    {
        get
        {
            var total  = _mcpServerStatus.Count;
            var online = _mcpServerStatus.Count(kv => kv.Value == true);
            var conn   = total == 0 || _mcpServerStatus.Any(kv => kv.Value == null);
            var allOk  = total > 0 && online == total;
            var anyOk  = online > 0;
            // BUG-049 — these four were Italian literals in a widget that ships ten languages,
            // and McpStatusBadge rendered the same four in English. Both now read the table.
            return conn  ? L.Get("mcp.connecting")
                 : allOk ? L.Get("mcp.allOnline")
                 : anyOk ? string.Format(L.Get("mcp.someOnline"), online, total)
                         : L.Get("mcp.offline");
        }
    }

    /// <summary>Tooltip and accessible name for the A2A pill (BUG-048, BUG-049).</summary>
    private string A2APillTitle => L.Get("a2a.pill");
    private string _currentAction = string.Empty;

    private readonly List<ChatMessage>  _messages           = [];
    private readonly List<DateTime>     _messageTimestamps  = [];   // UTC (BUG-281); shown in the browser's zone
    private readonly System.Text.StringBuilder _streamingText = new();

    private ConfirmationRequest? _confirmRequest;
    private ElementReference     _scrollEl;

    // Story 750: where the focus goes when the panel opens and closes, a confirmation comes, a reply ends.
    private ElementReference     _fabEl;
    private ElementReference     _confirmEl;
    private ChatInput?           _input;
    private OnboardingTour?      _tour;
    private bool                 _focusInput;
    private bool                 _focusFab;
    private bool                 _focusConfirm;
    private bool                 _focusAfterReply;

    /// <summary>The panel's id, unique to this widget: the launcher controls it, the banner's ids start with it.</summary>
    private string PanelId { get; } = "bm-panel-" + Guid.NewGuid().ToString("N")[..8];
    private bool _voiceOutputEnabled  = false;
    private bool _voiceSynthSupported = false;
    // #17 — streaming TTS. Chunks are accumulated here and handed to JS a sentence at a time:
    // one interop call per token would put a SignalR round-trip on every chunk of every answer,
    // and a sentence is the unit the synthesis queue works in anyway.
    private readonly System.Text.StringBuilder _speechBuffer = new();
    private bool _speechOpen;

    // #18 — onboarding tour. Loaded lazily, the first time the widget is opened.
    private IReadOnlyList<MentorTourStep> _tourSteps = [];
    // The Language the steps were fetched in: after a switch the tour is fetched again in the new one.
    private MentorLanguage? _tourLanguage;
    private bool _tourOpen;
    private bool _tourChecked;
    private int  _tourIndex;
    private const string TourSeenKey = "mentoragent.tour.seen";
    // Where the user got to, so acting on a step resumes the tour instead of ending it. Separate
    // from the seen flag because they answer different questions: "is this user done with the
    // tour" and "how far in were they". Cleared when the tour is genuinely finished.
    private const string TourStepKey = "mentoragent.tour.step";

    private readonly Dictionary<int, IReadOnlyList<MentorRagResult>> _messageSources  = new();
    private IReadOnlyList<MentorRagResult>? _pendingRagSources;
    // Images produced by the hosted image-generation tool (#15), attached to the message being built.
    private IReadOnlyList<string>? _pendingImages;
    // #14 L2 — cards a tool returned during this turn, attached to the message on completion.
    private readonly Dictionary<int, IReadOnlyList<MentorCard>> _messageCards = new();
    private List<MentorCard>? _pendingCards;
    // null = connecting (pre-populated before lazy-init), true = online, false = offline
    private readonly Dictionary<string, bool?> _mcpServerStatus = new(StringComparer.OrdinalIgnoreCase);

    // â”€â”€ Lifecycle â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Story 750: the focus follows the panel, once it is rendered open or closed. Opened by the user, it goes to the
        // tour when the tour opened with it (A11), else to the field, or to the banner of a confirmation still waiting
        // (A6); a confirmation takes it on its banner when it comes; a turn that ends gives it back to the field the
        // message was sent from (A5), and so does a confirmation answered, its buttons gone.
        if (_focusConfirm && _open && _confirmRequest is not null && !_tourOpen)
        {
            _focusConfirm = false;
            _focusInput = false;
            try { await _confirmEl.FocusAsync(); } catch (Exception ex) when (ex is JSException or InvalidOperationException or TaskCanceledException) { }
        }
        if (_focusInput && _open)
        {
            _focusInput = false;
            try
            {
                if (_tourOpen && _tour is not null) await _tour.FocusAsync();
                else if (_input is not null) await _input.FocusAsync();
            }
            catch (Exception ex) when (ex is JSException or InvalidOperationException or TaskCanceledException) { }
        }
        // Over means not busy and no longer awaiting the reply: the render right after the send comes before the server
        // reports the turn busy (on WebAssembly a round trip later), and a focus then is lost when the field is disabled.
        // An open tour keeps it (BUG-259): it is a modal dialog, and it gives the focus to the field itself when it closes.
        if (_focusAfterReply && _open && !_busy && !_awaitingReply && !_tourOpen && _confirmRequest is null && _input is not null)
        {
            _focusAfterReply = false;
            try { await _input.FocusAsync(); } catch (Exception ex) when (ex is JSException or InvalidOperationException or TaskCanceledException) { }
        }
        if (_focusFab && !_open)
        {
            _focusFab = false;
            try { await _fabEl.FocusAsync(); } catch (Exception ex) when (ex is JSException or InvalidOperationException or TaskCanceledException) { }
        }

        if (firstRender)
        {
            var opt = Options.Value;

            // On <html>, the :root the inline block had, through the CSSOM: a strict Content-Security-Policy
            // refuses a <style> block or a style attribute, not style.setProperty (BUG-213). Until this runs,
            // on a prerendered page for instance, the accent is the theme's own.
            var accent = PrimaryColorVars(opt.PrimaryColor);
            // BUG-261: the first calls wait for the widget's script, which may come after this render.
            if (accent.Count > 0 || opt.EnableVoiceOutput) await WhenScriptReadyAsync();
            if (accent.Count > 0)
            {
                try { await JS.InvokeVoidAsync("MentorAgent.setRootVars", accent); }
                catch { }
            }

            if (opt.EnableVoiceOutput)
            {
                try
                {
                    _voiceSynthSupported = await JS.InvokeAsync<bool>("MentorAgent.isSpeechSynthesisSupported");
                    // BUG-260: on, unless this visitor turned it off: someone with a screen reader turns it off once.
                    _voiceOutputEnabled  = _voiceSynthSupported && await LoadVoiceOutputChoiceAsync() != false;
                    if (_voiceSynthSupported) StateHasChanged();
                }
                catch { _voiceSynthSupported = false; }
            }

            await StartObservationAsync();
        }
    }

    // ── The widget's script (BUG-261) ─────────────────────────────────────────
    // The widget adds MentorAgent.js to the head itself (<HeadContent>). Without a prerender the script tag comes with
    // the first interactive render and the browser runs it later: the calls of that render found no MentorAgent, failed
    // without a word, and the voice and the primary colour stayed off for the visit.

    /// <summary>
    /// How long the first render waits for the script before it goes on without it, and how often it asks: 10 s and
    /// 100 ms, unless a test registers its own.
    /// </summary>
    internal sealed record ScriptWaiting(TimeSpan Wait, TimeSpan Poll)
    {
        internal static readonly ScriptWaiting Default = new(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));
    }

    private readonly CancellationTokenSource _gone = new();

    /// <summary>The script answered once: it stays in the page, and is not asked again.</summary>
    private bool _scriptReady;

    /// <summary>The Warning of a script that did not come was logged: the first render and the tour both wait for it.</summary>
    private bool _scriptMissingSaid;

    /// <summary>
    /// Waits until <c>MentorAgent.ready</c> answers: at once where the script is already in the page, as on a prerendered
    /// page or with the script in an <c>index.html</c>. Past the wait it logs a Warning, once for the widget, and goes on.
    /// Never throws. The first render waits for it (BUG-261), and so does the tour opened with the panel (BUG-270).
    /// </summary>
    private async Task WhenScriptReadyAsync()
    {
        if (_scriptReady) return;
        var (wait, poll) = Services.GetService(typeof(ScriptWaiting)) as ScriptWaiting ?? ScriptWaiting.Default;
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                await JS.InvokeVoidAsync("MentorAgent.ready", _gone.Token);
                _scriptReady = true;
                return;
            }
            catch (JSException)
            {
                // Not loaded yet.
            }
            catch (Exception ex) when (ex is InvalidOperationException or TaskCanceledException or OperationCanceledException
                                          or JSDisconnectedException or ObjectDisposedException)
            {
                return;   // no browser to ask (prerender), the circuit is gone, or the widget is
            }

            if (DateTime.UtcNow >= until)
            {
                if (_scriptMissingSaid) return;
                _scriptMissingSaid = true;
                Logger.LogWarning(
                    "[MentorAgent:UI] MentorAgent.js did not load within {Seconds} s: the voice output, the PrimaryColor "
                    + "and the onboarding tour of the widget are off. The widget adds the script with <HeadContent>: check "
                    + "that the page has a <HeadOutlet>, or that its index.html names "
                    + "_content/Novior.MentorAgent.Abstractions/js/MentorAgent.js.",
                    wait.TotalSeconds);
                return;
            }

            try { await Task.Delay(poll, _gone.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    // Story 1640 — the observation of the pages (page.observe), when the application has it on.
    private IJSObjectReference? _observation;
    private DotNetObjectReference<MentorPageObservation>? _observationRef;

    private async Task StartObservationAsync()
    {
        if (Services.GetService(typeof(IMentorPageObserver)) is not IMentorPageObserver { IsOn: true } observer) return;
        try
        {
            _observation = await JS.InvokeAsync<IJSObjectReference>("import", MentorPageObservation.Module);
            _observationRef = DotNetObjectReference.Create(new MentorPageObservation(observer, Logger));
            await _observation.InvokeVoidAsync("start", _observationRef);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException)
        {
            Logger.LogDebug("[MentorAgent:UI] page.observe: the observation of the pages could not start ({Type}).", ex.GetType().Name);
        }
    }

    private void StopObservation()
    {
        var module = _observation;
        _observation = null;
        if (module is not null) _ = StopAsync(module);
        _observationRef?.Dispose();
        _observationRef = null;

        static async Task StopAsync(IJSObjectReference module)
        {
            try
            {
                await module.InvokeVoidAsync("stop");
                await module.DisposeAsync();
            }
            catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException)
            {
                // The page or the circuit is already gone: nothing is observed any more.
            }
        }
    }

    protected override void OnInitialized()
    {
        // Pre-populate MCP servers as null ("connecting") so the badge is visible
        // immediately at startup — before lazy initialisation fires on the first message.
        var opt = Options.Value;
        foreach (var name in opt.McpServerNames)
            _mcpServerStatus[name] = null;

        State.OnStreamingChunk        += OnChunk;
        State.OnStreamingCompleted    += OnCompleted;
        State.OnBusyChanged           += OnBusy;
        State.OnActionExecuting       += OnActionExecuting;
        State.OnActionCompleted       += OnActionCompleted;
        State.OnActionFailed          += OnActionFailed;
        State.OnError                 += OnError;
        State.OnConfirmationRequired  += OnConfirmationRequired;
        State.OnNavigationRequested   += OnNavigationRequested;
        State.OnRagSourcesReady       += OnRagSourcesReady;
        State.OnGeneratedImages       += OnGeneratedImages;
        State.OnCardsReady            += OnCardsReady;
        State.OnMcpServerStatusChanged += OnMcpServerStatusChanged;
        State.OnHostedToolsDeclared   += OnHostedToolsDeclared;
        State.OnTeamMemberSpeaking    += OnTeamMemberSpeaking;

        // Story 1290 — the application's switch: none registered, the assistant is on.
        _assistantStatus = Services.GetService(typeof(IMentorAssistantStatus)) as IMentorAssistantStatus;
        if (_assistantStatus is not null) _assistantStatus.Changed += OnAssistantStatusChanged;
    }

    private IMentorAssistantStatus? _assistantStatus;

    /// <summary>Story 1290 — the application turned its assistant off: nothing can be sent, and the widget says why.</summary>
    private bool AssistantOff => _assistantStatus is { IsOn: false };

    /// <summary>
    /// Raised by the application's service, possibly on a background thread, and only when the value changed: the
    /// widget renders again on its own dispatcher, and returns at once. A circuit already gone has nothing to render.
    /// </summary>
    private void OnAssistantStatusChanged(object? sender, EventArgs e)
    {
        try
        {
            _ = InvokeAsync(StateHasChanged);
        }
        catch (ObjectDisposedException)
        {
            // The renderer is disposed: the widget is gone.
        }
    }

    public void Dispose()
    {
        if (_assistantStatus is not null) _assistantStatus.Changed -= OnAssistantStatusChanged;
        State.OnStreamingChunk        -= OnChunk;
        State.OnStreamingCompleted    -= OnCompleted;
        State.OnBusyChanged           -= OnBusy;
        State.OnActionExecuting       -= OnActionExecuting;
        State.OnActionCompleted       -= OnActionCompleted;
        State.OnActionFailed          -= OnActionFailed;
        State.OnError                 -= OnError;
        State.OnConfirmationRequired  -= OnConfirmationRequired;
        State.OnNavigationRequested   -= OnNavigationRequested;
        State.OnRagSourcesReady       -= OnRagSourcesReady;
        State.OnGeneratedImages       -= OnGeneratedImages;
        State.OnCardsReady            -= OnCardsReady;
        State.OnMcpServerStatusChanged -= OnMcpServerStatusChanged;
        State.OnHostedToolsDeclared   -= OnHostedToolsDeclared;
        State.OnTeamMemberSpeaking    -= OnTeamMemberSpeaking;
        StopObservation();
        _gone.Cancel();
        _gone.Dispose();
    }

    // â”€â”€ UI Actions â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    private Task Toggle() { if (_open) { Close(); return Task.CompletedTask; } return Open(); }

    private async Task Open()
    {
        _open = true;
        _unread = 0;
        _focusInput = true;   // story 750: the focus goes to the message's field
        _focusConfirm = _confirmRequest is not null;   // A6: or to the confirmation still waiting, the field being disabled
        if (!_followingKeyboard)
        {
            // BUG-283: on a phone the panel follows the keyboard. Opened by a click, so the script is there.
            _followingKeyboard = true;
            try { await JS.InvokeVoidAsync("MentorAgent.followKeyboard"); }
            catch { }
        }
        await MaybeStartTourAsync();
    }

    private void Close()
    {
        _open = false;
        _focusFab = true;   // story 750: the focus goes back to the button that opens it
    }

    /// <summary>
    /// Story 750 — Esc closes the innermost layer first: the tour, the image URL's field, a detail opened in the header;
    /// then the panel. A confirmation waiting for its answer is never answered by it: closing the panel decides nothing,
    /// and the banner is there again when the panel opens.
    /// </summary>
    private async Task OnPanelKeyDown(KeyboardEventArgs e)
    {
        if (e.Key != "Escape" || !_open) return;
        if (_tourOpen) { await CloseTour(); return; }
        if (_input?.CloseInnerLayer() == true) return;
        if (_hostedDetailOpen || _mcpDetailOpen || _a2aDetailOpen)
        {
            _hostedDetailOpen = _mcpDetailOpen = _a2aDetailOpen = false;
            return;
        }
        Close();
    }

    // ── Onboarding tour (#18) ─────────────────────────────────────────────────

    /// <summary>
    /// Shows the tour the first time this user opens the widget. Everything here is deliberately
    /// lazy: an app with the tour disabled pays nothing, and an app with it enabled pays only when
    /// someone actually opens the chat — not on every page render.
    /// </summary>
    private async Task MaybeStartTourAsync()
    {
        if (_tourChecked || !Options.Value.EnableOnboardingTour) return;
        _tourChecked = true;

        if (Services.GetService(typeof(IMentorTour)) is not IMentorTour tour)
        {
            Logger.LogWarning(
                "[MentorAgent:UI] EnableOnboardingTour is on but no IMentorTour is registered — no tour will be shown.");
            return;
        }

        try
        {
            // BUG-270: the panel may open before the browser has run the widget's script, which comes with the first
            // render; asked at once, flagGet failed and the tour, already checked, stayed closed for the visit.
            await WhenScriptReadyAsync();
            if (await JS.InvokeAsync<bool>("MentorAgent.flagGet", TourSeenKey)) return;

            _tourSteps = await tour.GetStepsAsync(Language);
            _tourLanguage = Language;
            // No steps is a legitimate answer (an app with no [MentorPage]); do not mark it seen,
            // so a later deployment that does have pages still gets its first run.
            if (_tourSteps.Count == 0) return;

            var saved = await LoadTourIndexAsync();
            // Past the end: a shorter tour shipped since, and there is nothing left to resume to.
            if (Core.TourProgress.IsExhausted(saved, _tourSteps.Count)) { await EndTourAsync(); return; }

            _tourIndex = Core.TourProgress.OpenAt(saved, _tourSteps.Count);
            _tourOpen = true;
            _focusInput = _open;   // story 750, A11: the tour opens after the panel or from its button; the focus goes to it
            StateHasChanged();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[MentorAgent:UI] The onboarding tour could not be started.");
        }
    }

    /// <summary>Where this user left off, or 0. Never throws — a broken value just starts over.</summary>
    private async Task<int> LoadTourIndexAsync()
    {
        try
        {
            var raw = await JS.InvokeAsync<string?>("MentorAgent.valueGet", TourStepKey);
            return Core.TourProgress.ParseSavedIndex(raw);
        }
        catch { return 0; }
    }

    /// <summary>
    /// Closes the tour for good: skipped or completed. Both clear the resume position — the point
    /// of keeping it is an *unfinished* tour, and leaving it behind would strand the replay button
    /// on the last step the user happened to reach.
    /// </summary>
    private async Task EndTourAsync()
    {
        // Story 750: the tour leaves the focus in the field, not on the page; or on a confirmation that came meanwhile,
        // inert until now (BUG-262).
        if (_tourOpen && _open)
        {
            if (_confirmRequest is not null) _focusConfirm = true;
            else _focusInput = true;
        }
        _tourOpen = false;
        _tourIndex = 0;
        try
        {
            await JS.InvokeVoidAsync("MentorAgent.flagSet", TourSeenKey);
            await JS.InvokeVoidAsync("MentorAgent.valueClear", TourStepKey);
        }
        catch { }
        StateHasChanged();
    }

    private Task CloseTour() => EndTourAsync();

    /// <summary>
    /// Suspends the tour at <paramref name="resumeAt"/> without marking it seen. Acting on a step —
    /// tapping its question, opening its screen — is engagement, not dismissal, and treating it as
    /// "done" cost the user every remaining step for having used the tour as intended.
    /// </summary>
    private async Task SuspendTourAsync(int resumeAt)
    {
        _tourOpen = false;
        _tourIndex = resumeAt;
        try { await JS.InvokeVoidAsync("MentorAgent.valueSet", TourStepKey, resumeAt); } catch { }
        StateHasChanged();
    }

    /// <summary>Remembers the step the user is on, so a reload does not lose their place.</summary>
    private async Task OnTourIndexChanged(int index)
    {
        _tourIndex = index;
        try { await JS.InvokeVoidAsync("MentorAgent.valueSet", TourStepKey, index); } catch { }
    }

    /// <summary>
    /// Replays the tour on demand, ignoring the "already seen" flag. It resumes at the saved
    /// position rather than restarting: a user who left at step 2 wants step 3, not step 1 again.
    /// </summary>
    internal async Task ReplayTour()
    {
        // Every early exit below logs. The button is visible whenever EnableOnboardingTour is on,
        // so a silent return here is a button that does nothing with no way to find out why —
        // which is exactly how this was reported.
        if (Services.GetService(typeof(IMentorTour)) is not IMentorTour tour)
        {
            Logger.LogWarning(
                "[MentorAgent:UI] Replay tour: no IMentorTour is registered, so there is nothing to show.");
            return;
        }
        try
        {
            // A tour fetched in another language is fetched again in the widget's (story 536).
            if (_tourSteps.Count == 0 || _tourLanguage != Language)
            {
                _tourSteps = await tour.GetStepsAsync(Language);
                _tourLanguage = Language;
            }
            if (_tourSteps.Count == 0)
            {
                Logger.LogWarning(
                    "[MentorAgent:UI] Replay tour: the tour has no steps. In a headless/WASM host check that "
                    + "GET /mentor/tour answers and that the server has [MentorPage] pages; the server "
                    + "serves the tour whether or not it sets EnableOnboardingTour.");
                return;
            }
            var saved = await LoadTourIndexAsync();
            // A finished tour has no saved position, so replay starts over — which is what the
            // button means once there is nothing left to resume.
            _tourIndex = Core.TourProgress.IsExhausted(saved, _tourSteps.Count)
                ? 0
                : Core.TourProgress.OpenAt(saved, _tourSteps.Count);

            _tourOpen = true;
            _focusInput = _open;   // story 750, A11: the tour opens after the panel or from its button; the focus goes to it
            StateHasChanged();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[MentorAgent:UI] The onboarding tour could not be replayed.");
        }
    }

    private async Task TourNavigate(string url)
    {
        // Resume past this step: the user has taken its suggestion, so replaying it is a step back.
        await SuspendTourAsync(Core.TourProgress.ResumeAfter(_tourIndex));
        Nav.NavigateTo(url);
    }

    private async Task TourAsk(string question)
    {
        await SuspendTourAsync(Core.TourProgress.ResumeAfter(_tourIndex));
        await SendMessage(question);
    }

    /// <summary>
    /// Set from the moment a message is sent until the transport reports the turn — busy, a reply, an
    /// error — or the send ends. On WebAssembly the busy flag comes back over the hub a round trip later,
    /// and a reset in between let the reply land in the new conversation.
    /// </summary>
    private bool _awaitingReply;

    /// <summary>Whether "New conversation" is available: not while a reply or a confirmation is pending.</summary>
    private bool CanReset => !_busy && !_awaitingReply && _confirmRequest is null;

    private async Task ResetSession()
    {
        // A reset during a turn cleared the transcript and the old reply then streamed into the new
        // one; during a confirmation it left the banner hanging over it. Stop the turn or answer the
        // banner first — the button is disabled meanwhile, and this repeats the guard for a click that
        // raced the re-render.
        if (!CanReset) return;

        _messages.Clear();
        _messageTimestamps.Clear();
        _streamingText.Clear();
        _messageSources.Clear();
        _messageCards.Clear();
        _pendingRagSources = null;
        _pendingCards = null;
        _currentAction = string.Empty;
        await StopSpeakingAsync();

        try
        {
            await Orchestrator.ResetSessionAsync();
        }
        catch (Exception ex)
        {
            // BUG-109: a reset the transport could not deliver must not reach the page's error UI. The
            // transcript is already cleared, and a connection that failed to carry the reset is not
            // carrying the old conversation either — the next message opens a fresh one.
            Logger.LogWarning(ex, "[MentorAgent:UI] New conversation: the reset did not reach the server.");
        }

        StateHasChanged();
    }

    /// <summary>Text-only send — used by the welcome suggestion chips.</summary>
    private Task SendMessage(string text) => SendUserMessage(new MentorUserMessage(text));

    /// <summary>
    /// Sends a user turn, optionally carrying attached images (#13). The local echo is built from the
    /// same content parts the orchestrator sends, so the bubble shows exactly what the model receives.
    /// </summary>
    // -- BUG-281: the time of the messages ---------------------------------------------------------------------------

    private bool _zoneAsked;
    private TimeZoneInfo? _browserZone;

    /// <summary>
    /// BUG-281 — the time a message was sent, in the browser's zone. Up to 1.5.0 it was <see cref="DateTime.Now"/> of
    /// the process: on a server in UTC the user saw the hour an hour or two behind. The server's zone until the browser
    /// says its own, and when it names one .NET does not know.
    /// </summary>
    private DateTime ShownTime(DateTime utc)
        => _browserZone is { } zone ? TimeZoneInfo.ConvertTimeFromUtc(utc, zone) : utc.ToLocalTime();

    private async Task LoadBrowserZoneAsync()
    {
        try
        {
            var id = await JS.InvokeAsync<string?>("MentorAgent.timeZone");
            if (string.IsNullOrWhiteSpace(id)) return;
            _browserZone = TimeZoneInfo.FindSystemTimeZoneById(id);
            await InvokeAsync(StateHasChanged);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No script, a zone .NET does not know, a circuit gone: the server's zone, as before.
        }
    }

    private async Task SendUserMessage(MentorUserMessage msg)
    {
        if (_busy || AssistantOff) return;
        if (string.IsNullOrWhiteSpace(msg.Text) && !msg.HasAttachments) return;
        _focusAfterReply = true;   // story 750, A5: the field is disabled while the reply comes; then the focus is back
        // BUG-258: the turn has begun before the first await. The render of that await came with neither busy nor
        // awaiting set: it spent the focus on the field, the field was then disabled, and the focus was lost.
        _awaitingReply = true;

        // #17 barge-in — sending is taking the floor. Without this the previous answer keeps
        // playing over the new question, and in hands-free mode into the open microphone.
        if (_voiceOutputEnabled && Options.Value.VoiceBargeIn)
            await StopSpeakingAsync();

        // BUG-281: the browser's time zone, asked once, without holding the turn: the times are shown in it when it
        // comes, and in the server's until then.
        if (!_zoneAsked)
        {
            _zoneAsked = true;
            _ = LoadBrowserZoneAsync();
        }

        _messages.Add(BuildEcho(msg));
        _messageTimestamps.Add(DateTime.UtcNow);
        _streamingText.Clear();
        StateHasChanged();
        await ScrollToBottom();

        // Fire-and-forget, but never silently: if the send itself fails (e.g. the transport
        // rejected the payload) the user must see something rather than a chat that just sits there.
        // The send ends with the turn on every transport, so its end also releases the reset guard.
        // With the widget's Language, which the server answers the turn in (story 536); none means the application's.
        _ = Orchestrator.SendMessageAsync(msg with { Language = Language })
                        .ContinueWith(t =>
                        {
                            if (t.IsFaulted) ShowSendFailure(t.Exception!);
                            else _ = InvokeAsync(() => { _awaitingReply = false; StateHasChanged(); });
                        }, TaskScheduler.Default);
    }

    private void ShowSendFailure(AggregateException error)
        => InvokeAsync(() =>
        {
            var ex = error.GetBaseException();
            Logger.LogError(ex, "[MentorAgent:UI] Sending the message failed.");
            _busy = false;
            _awaitingReply = false;
            // The exception's text is for the log: it is a transport's or a server's internal message, and
            // the chat showed it as it was (BUG-147).
            _messages.Add(new ChatMessage(ChatRole.Assistant, $"⚠ {L.Get("error.send")}"));
            _messageTimestamps.Add(DateTime.UtcNow);
            StateHasChanged();
        });

    private static ChatMessage BuildEcho(MentorUserMessage msg)
    {
        if (!msg.HasAttachments)
            return new ChatMessage(ChatRole.User, msg.Text);

        var contents = new List<AIContent>();
        if (!string.IsNullOrWhiteSpace(msg.Text))
            contents.Add(new TextContent(msg.Text));
        foreach (var a in msg.Attachments!)
            if (a.ToAIContent() is { } c)
                contents.Add(c);
        return new ChatMessage(ChatRole.User, contents);
    }

    private async Task HandleConfirm()
    {
        Logger.LogDebug("[MentorAgent:UI] HandleConfirm called — _confirmRequest={IsNull}", _confirmRequest is null ? "NULL" : _confirmRequest.ActionId.ToString());
        var req = _confirmRequest;
        _confirmRequest = null;
        _focusAfterReply = true;   // story 750: its buttons gone, the focus goes back to the field once the turn is over
        StateHasChanged();
        if (req is not null)
            await State.ConfirmAsync(req.ActionId);
        else
            Logger.LogWarning("[MentorAgent:UI] HandleConfirm — _confirmRequest was null, ConfirmAsync NOT called");
    }

    private void HandleCancel()
    {
        Logger.LogDebug("[MentorAgent:UI] HandleCancel called — _confirmRequest={IsNull}", _confirmRequest is null ? "NULL" : _confirmRequest.ActionId.ToString());
        var req = _confirmRequest;
        _confirmRequest = null;
        _focusAfterReply = true;   // story 750: its buttons gone, the focus goes back to the field once the turn is over
        StateHasChanged();
        if (req is not null)
            State.Cancel(req.ActionId);
        else
            Logger.LogWarning("[MentorAgent:UI] HandleCancel — _confirmRequest was null, Cancel NOT called");
    }

    private async Task CancelRequest()
    {
        Orchestrator.CancelCurrentRequest();
        // Stop means stop: text generation and the voice reading it out are one action to the user.
        await StopSpeakingAsync();
    }

    // â”€â”€ Event Handlers â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    private void OnChunk(string chunk)
        => InvokeAsync(async () =>
        {
            _streamingText.Append(chunk);
            StateHasChanged();
            _ = ScrollToBottom();
            await PushSpeechAsync(chunk);
        });

    /// <summary>
    /// Feeds the streaming synthesis queue (#17). Held back until the pending text reaches a
    /// sentence boundary — or grows past a sentence's worth without one, which is what a list or a
    /// long clause looks like — so the interop traffic is per sentence, not per token.
    /// </summary>
    private async Task PushSpeechAsync(string chunk)
    {
        if (!_voiceOutputEnabled || !Options.Value.VoiceStreaming) return;

        _speechBuffer.Append(chunk);
        if (!HasSentenceBoundary(chunk) && _speechBuffer.Length < 240) return;

        var pending = _speechBuffer.ToString();
        _speechBuffer.Clear();
        try
        {
            if (!_speechOpen)
            {
                // Claim the session *before* awaiting. The await yields, and the next chunk's
                // continuation runs while this one is still in flight: with the flag set after
                // the call, both chunks passed the check and opened a session, and the second
                // beginSpeech reset the queue the first had just filled.
                _speechOpen = true;
                await JS.InvokeVoidAsync("MentorAgent.beginSpeech",
                                         L.Language.ToIsoCode(), Options.Value.VoiceRate);
            }
            await JS.InvokeVoidAsync("MentorAgent.pushSpeech", pending);
        }
        catch { /* JS gone (circuit closing) — the answer is still on screen */ }
    }

    private static bool HasSentenceBoundary(string s)
    {
        foreach (var c in s)
            if (c is '.' or '!' or '?' or '…' or '\n') return true;
        return false;
    }

    /// <summary>Silences playback and drops anything still buffered (#17).</summary>
    private async Task StopSpeakingAsync()
    {
        _speechBuffer.Clear();
        _speechOpen = false;
        try { await JS.InvokeVoidAsync("MentorAgent.stopSpeaking"); } catch { }
    }

    private void OnCompleted()
        => InvokeAsync(async () =>
        {
            // A hosted image-generation turn can answer with an image and no text at all, and a
            // card-only turn is the same shape (#14), so the message is committed when there is any
            // of the three.
            if (_streamingText.Length > 0
                || _pendingImages is { Count: > 0 }
                || _pendingCards is { Count: > 0 })
            {
                var text = _streamingText.ToString();
                _messages.Add(BuildAssistantMessage(text, _pendingImages));
                _messageTimestamps.Add(DateTime.UtcNow);

                if (_pendingRagSources is { Count: > 0 })
                {
                    _messageSources[_messages.Count - 1] = _pendingRagSources;
                    _pendingRagSources = null;
                }

                if (_pendingCards is { Count: > 0 })
                {
                    _messageCards[_messages.Count - 1] = _pendingCards;
                    _pendingCards = null;
                }

                _pendingImages = null;
                _streamingText.Clear();
                if (!_open) _unread++;

                if (_voiceOutputEnabled && !string.IsNullOrWhiteSpace(text))
                {
                    try
                    {
                        if (_speechOpen)
                        {
                            // Flush the tail — the last sentence usually has no trailing space,
                            // so the JS boundary scan deliberately left it in the buffer.
                            if (_speechBuffer.Length > 0)
                                await JS.InvokeVoidAsync("MentorAgent.pushSpeech", _speechBuffer.ToString());
                            await JS.InvokeVoidAsync("MentorAgent.endSpeech");
                        }
                        else
                        {
                            // Streaming off, or an answer too short to have crossed a boundary:
                            // one utterance for the whole thing.
                            await JS.InvokeVoidAsync("MentorAgent.speak", text,
                                                     L.Language.ToIsoCode(), Options.Value.VoiceRate);
                        }
                    }
                    catch { }
                    finally
                    {
                        _speechBuffer.Clear();
                        _speechOpen = false;
                    }
                }
            }
            StateHasChanged();
            _ = ScrollToBottom();
        });

    private void OnBusy(bool busy)
        => InvokeAsync(() =>
        {
            _busy = busy;
            _awaitingReply = false;

            // A confirmation is only ever raised while the turn is busy, so a banner still up when the
            // turn ends — Stop pressed while it was showing — has nobody left waiting for its answer.
            if (!busy) _confirmRequest = null;
            StateHasChanged();
        });

    private void OnActionExecuting(string action)
        => InvokeAsync(() => { _currentAction = action; StateHasChanged(); });

    private void OnActionCompleted(string _)
        => InvokeAsync(() => { _currentAction = string.Empty; StateHasChanged(); });

    private void OnActionFailed(string error)
        => InvokeAsync(() =>
        {
            _currentAction = string.Empty;
            _messages.Add(new ChatMessage(ChatRole.Assistant, $"⚠ {string.Format(L.Get("error.action"), error)}"));
            _messageTimestamps.Add(DateTime.UtcNow);
            StateHasChanged();
        });

    private void OnError(string error)
        => InvokeAsync(() =>
        {
            _awaitingReply = false;
            _messages.Add(new ChatMessage(ChatRole.Assistant, $"⚠ {error}"));
            _messageTimestamps.Add(DateTime.UtcNow);
            StateHasChanged();
        });

    private void OnConfirmationRequired(ConfirmationRequest req)
        => InvokeAsync(() => { _confirmRequest = req; _focusConfirm = true; StateHasChanged(); });

    private void OnNavigationRequested(string url)
        => InvokeAsync(() => { Nav.NavigateTo(url); StateHasChanged(); });

    private void OnRagSourcesReady(IReadOnlyList<MentorRagResult> sources)
        => _pendingRagSources = sources.Count > 0 ? sources : null;

    private void OnGeneratedImages(IReadOnlyList<string> images)
        => _pendingImages = images.Count > 0 ? images : null;

    /// <summary>
    /// Builds the assistant message, attaching any provider-generated images (#15) as content parts.
    /// MessageBubble reads images off the message itself, so this is all the rendering needs.
    /// </summary>
    private static ChatMessage BuildAssistantMessage(string text, IReadOnlyList<string>? images)
        => MessageBubble.MarkAiGenerated(BuildAssistantContent(text, images));

    private static ChatMessage BuildAssistantContent(string text, IReadOnlyList<string>? images)
    {
        if (images is not { Count: > 0 })
            return new ChatMessage(ChatRole.Assistant, text);

        var contents = new List<AIContent>(images.Count + 1);
        if (!string.IsNullOrWhiteSpace(text))
            contents.Add(new TextContent(text));

        foreach (var src in images)
        {
            // The reporter hands over ready-to-render sources: a data: URI when the provider returned
            // bytes, an absolute URL when it returned a link. Anything else is dropped rather than
            // interpolated into markup.
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                contents.Add(new DataContent(src));
            else if (Uri.TryCreate(src, UriKind.Absolute, out var uri)
                     && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                contents.Add(new UriContent(uri, "image/*"));
        }

        return new ChatMessage(ChatRole.Assistant, contents);
    }

    private void OnMcpServerStatusChanged(string serverName, bool connected)
        => InvokeAsync(() => { _mcpServerStatus[serverName] = connected; StateHasChanged(); });

    // ── Generative cards (#14 L2) ─────────────────────────────────────────────

    /// <summary>
    /// Collects the cards a tool returned. They are held until the turn ends and then attached to
    /// the message, so a card never appears above the sentence that introduces it.
    /// </summary>
    private void OnCardsReady(IReadOnlyList<MentorCard> cards)
        => InvokeAsync(() =>
        {
            (_pendingCards ??= []).AddRange(cards);
            StateHasChanged();
        });

    /// <summary>
    /// Runs a card button. Every branch acts on a value written by the tool that built the card, not
    /// by the model — which is why a card is allowed to navigate or to fire a UI action at all.
    /// </summary>
    private Func<MentorCardAction, Task>? _cardDispatch;

    /// <summary>
    /// <see cref="OnCardAction"/>, cascaded around the cards so a <c>CardTemplate</c>'s own
    /// <c>&lt;MentorCardView&gt;</c> reaches it. One instance for the widget's lifetime (IsFixed).
    /// </summary>
    private Func<MentorCardAction, Task> CardDispatch => _cardDispatch ??= OnCardAction;

    private async Task OnCardAction(MentorCardAction action)
    {
        switch (action.Kind)
        {
            case MentorCardActionKind.SendMessage:
                await SendMessage(action.Value);
                break;

            case MentorCardActionKind.Navigate:
                Nav.NavigateTo(action.Value);
                break;

            case MentorCardActionKind.UIAction:
                await RunUIActionAsync(action.Value);
                break;
        }
    }

    /// <summary>
    /// Runs a UI action the current page registered. Resolved at click time, not when the card was
    /// built: the user may have navigated since, and a handler from the previous page would either
    /// be gone or — worse — still hold a reference to a disposed component.
    /// </summary>
    private async Task RunUIActionAsync(string actionName)
    {
        if (Services.GetService(typeof(IMentorPageContext)) is not IMentorPageContext page) return;

        if (!page.UIActions.TryGetValue(actionName, out var reg))
        {
            Logger.LogWarning(
                "[MentorAgent:Cards] The card asked for UI action '{Action}', which the current page does not register.",
                actionName);
            return;
        }

        State.NotifyUIActionExecuting(actionName);
        try
        {
            if (reg.HandlerAsync is not null) await reg.HandlerAsync(null);
            else reg.Handler(null);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[MentorAgent:Cards] UI action '{Action}' failed.", actionName);
        }
        State.NotifyUIActionCompleted(actionName);
    }

    private void OnHostedToolsDeclared(MentorHostedTools tools)
        => InvokeAsync(() => { _declaredHostedTools = tools; StateHasChanged(); });

    private void OnTeamMemberSpeaking(string teamName, string memberName)
        => InvokeAsync(() =>
        {
            var prefix = L.Get("action.team.analyzing").TrimEnd('.').TrimEnd(' ');
            var friendly = ToFriendlyName(memberName);
            _currentAction = $"{prefix} · {friendly}";
            StateHasChanged();
        });

    // â”€â”€ Voice Output â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    internal async Task ToggleVoiceOutput()
    {
        _voiceOutputEnabled = !_voiceOutputEnabled;
        if (!_voiceOutputEnabled)
            await StopSpeakingAsync();
        // BUG-260: remembered in this browser, as the tour's progress is; a browser that refuses keeps it for the visit.
        try { await JS.InvokeVoidAsync("MentorAgent.valueSet", VoiceOutputKey, _voiceOutputEnabled ? "1" : "0"); } catch { }
        StateHasChanged();
    }

    /// <summary>The visitor's choice of the voice, remembered in this browser (BUG-260).</summary>
    private const string VoiceOutputKey = "mentoragent.voice.output";

    /// <summary>The choice this visitor made, or null when there is none. Never throws.</summary>
    private async Task<bool?> LoadVoiceOutputChoiceAsync()
    {
        try
        {
            return await JS.InvokeAsync<string?>("MentorAgent.valueGet", VoiceOutputKey) switch
            {
                "0" => false,
                "1" => true,
                _   => null,
            };
        }
        catch { return null; }
    }

    // â”€â”€ Theme builder â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>
    /// The stylesheet of this package a theme links, from <c>css/themes</c>, and the media it applies to.
    /// Null for <see cref="MentorTheme.Default"/> and <see cref="MentorTheme.Custom"/>, which override nothing.
    /// <see cref="MentorTheme.Auto"/> is Minimal for a system that asks for light, and Default otherwise.
    /// </summary>
    private static (string File, string? Media)? ThemeStylesheet(MentorTheme theme) => theme switch
    {
        MentorTheme.Dark    => ("dark", null),
        MentorTheme.Minimal => ("minimal", null),
        MentorTheme.Auto    => ("minimal", "(prefers-color-scheme: light)"),
        _                   => null,
    };

    /// <summary>
    /// The variables a <c>PrimaryColor</c> sets: the accent, and from a 6-digit hex also the pressed shade,
    /// the glow, the accent border and the FAB shadow. Empty without one.
    /// </summary>
    private static Dictionary<string, string> PrimaryColorVars(string? primaryColor)
    {
        var vars = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(primaryColor)) return vars;

        vars["--bm-accent"] = primaryColor;
        if (TryParseHexColor(primaryColor, out var r, out var g, out var b))
        {
            vars["--bm-accent-dark"]   = $"rgb({(int)(r*.82)},{(int)(g*.82)},{(int)(b*.82)})";
            vars["--bm-accent-glow"]   = $"rgba({r},{g},{b},.35)";
            vars["--bm-border-accent"] = $"rgba({r},{g},{b},.3)";
            vars["--bm-shadow-fab"]    = $"0 8px 32px rgba({r},{g},{b},.4),0 2px 8px rgba(0,0,0,.5)";
        }
        return vars;
    }

    private static bool TryParseHexColor(string hex, out int r, out int g, out int b)
    {
        r = g = b = 0;
        hex = hex.TrimStart('#');
        return hex.Length == 6
            && int.TryParse(hex[0..2], System.Globalization.NumberStyles.HexNumber, null, out r)
            && int.TryParse(hex[2..4], System.Globalization.NumberStyles.HexNumber, null, out g)
            && int.TryParse(hex[4..6], System.Globalization.NumberStyles.HexNumber, null, out b);
    }

    private static string ToFriendlyName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return name;
        name = name.Replace("Agent", "").Replace("Team", "").Trim();
        return System.Text.RegularExpressions.Regex.Replace(name, "([a-z])([A-Z])", "$1 $2");
    }

    // â”€â”€ Scroll â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    private async Task ScrollToBottom()
    {
        try { await JS.InvokeVoidAsync("MentorAgent.scrollToBottom", _scrollEl); }
        catch { }
    }
}
