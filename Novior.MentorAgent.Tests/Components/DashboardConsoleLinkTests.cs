using System.Net;
using System.Text.RegularExpressions;
using Bunit;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Novior.MentorAgent.Abstractions.Components;
using Novior.MentorAgent.Abstractions.Core;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Xunit;

namespace Novior.MentorAgent.Tests.Components;

/// <summary>
/// The line under the dashboard with a link to the console's page (<c>ShowConsoleLink</c>). Four properties matter:
///
/// <list type="number">
/// <item>it is off by default, and then the dashboard is exactly the one with the link off;</item>
/// <item>on, it is one link to a fixed address, opened in a new tab with no opener and no referrer;</item>
/// <item>it sends nothing: the address has no query and no fragment, nothing is loaded, and rendering makes no
/// request;</item>
/// <item>it speaks the dashboard's language and says "console" in it, never a product's name.</item>
/// </list>
/// </summary>
public sealed class DashboardConsoleLinkTests : ComponentTestBase
{
    private const string ConsolePage = "https://docs.mentoragent.net/console/from-the-dashboard";
    private const string EnglishSentence = "This dashboard shows one application; the console shows them all.";
    private const string EnglishLink = "About the console";

    private static readonly DateTimeOffset T0 = new(2026, 8, 13, 10, 0, 0, TimeSpan.Zero);

    /// <summary>A dashboard with figures: one model, two buckets, one action.</summary>
    private static MentorMetricsSnapshot Snapshot() => new()
    {
        TotalInputTokens = 1_000,
        TotalOutputTokens = 500,
        RequestCount = 10,
        TurnCount = 8,
        ModelId = "gpt-4o-mini",
        TopActions = [new("cancel_order", 3)],
        GeneratedAt = T0.AddHours(2),
        Models =
        [
            new MentorModelUsage
            {
                ModelId = "gpt-4o-mini",
                Kind = MentorModelKind.Cheap,
                InputTokens = 1_000, OutputTokens = 500, RequestCount = 10,
                AvgLatencyMs = 100,
                Series =
                [
                    new MentorUsagePoint { Timestamp = T0, InputTokens = 600, OutputTokens = 300, RequestCount = 6, AvgLatencyMs = 100 },
                    new MentorUsagePoint { Timestamp = T0.AddHours(1), InputTokens = 400, OutputTokens = 200, RequestCount = 4, AvgLatencyMs = 100 },
                ],
            },
        ],
    };

    /// <summary>The dashboard with figures; <paramref name="showConsoleLink"/> null leaves the parameter unset.</summary>
    private IRenderedComponent<MentorDashboard> RenderDash(bool? showConsoleLink, MentorLanguage? language = null)
        => Render<MentorDashboard>(p =>
        {
            p.Add(c => c.Snapshot, Snapshot());
            if (showConsoleLink is { } show) p.Add(c => c.ShowConsoleLink, show);
            if (language is { } lang) p.Add(c => c.Language, (MentorLanguage?)lang);
        });

    // bUnit numbers the event handlers of each render (blazor:onclick="3"): two renders are compared without them.
    private static string WithoutRendererIds(string markup)
        => Regex.Replace(markup, @"\s+blazor:[A-Za-z:]+(=""[^""]*"")?", "");

    // ── 1. Off by default ───────────────────────────────────────────────────────

    [Fact]
    public void Off_by_default_there_is_no_link_and_the_dashboard_is_the_one_with_the_link_off()
    {
        new MentorDashboard().ShowConsoleLink.Should().BeFalse();

        var byDefault = RenderDash(showConsoleLink: null);
        var off = RenderDash(showConsoleLink: false);

        byDefault.FindAll(".bm-dash__grid").Should().NotBeEmpty("the dashboard has figures, so the line would be there if it were on");
        byDefault.FindAll("a").Should().BeEmpty();
        byDefault.Markup.Should().NotContain("docs.mentoragent.net")
            .And.NotContain(EnglishSentence)
            .And.NotContain(EnglishLink);
        WithoutRendererIds(byDefault.Markup).Should().Be(WithoutRendererIds(off.Markup));
    }

    // ── 2. On: one link, a new tab, no opener, no referrer ──────────────────────

    [Fact]
    public void Turned_on_it_is_one_link_to_the_consoles_page_in_a_new_tab_with_no_opener_and_no_referrer()
    {
        var cut = RenderDash(showConsoleLink: true);

        var link = cut.FindAll("a").Should().ContainSingle().Subject;
        link.GetAttribute("href").Should().Be(ConsolePage);
        link.GetAttribute("target").Should().Be("_blank");
        (link.GetAttribute("rel") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Should().Contain("noopener", "the console's page gets no handle on the dashboard's window")
            .And.Contain("noreferrer", "the console's page is not told which application the reader came from");
        link.TextContent.Trim().Should().Be(EnglishLink);

        var line = link.ParentElement!;
        line.TextContent.Should().Contain(EnglishSentence);
        line.ClassList.Should().Contain("bm-dash__foot", "the line reuses the footer's style: no new CSS and no inline style");
        line.HasAttribute("style").Should().BeFalse();
    }

    // ── 3. It sends nothing: the address ────────────────────────────────────────

    [Fact]
    public void The_link_carries_nothing_its_address_is_fixed_with_no_query_or_fragment()
    {
        var cut = RenderDash(showConsoleLink: true);

        var href = cut.Find("a").GetAttribute("href")!;
        var uri = new Uri(href, UriKind.Absolute);
        uri.Scheme.Should().Be(Uri.UriSchemeHttps);
        uri.Host.Should().Be("docs.mentoragent.net");
        uri.Query.Should().BeEmpty("a query could carry the application's name, its model or its figures");
        uri.Fragment.Should().BeEmpty();
        href.Should().NotContain("gpt-4o-mini").And.NotContain("cancel_order");

        Regex.Matches(cut.Markup, Regex.Escape("docs.mentoragent.net")).Count
            .Should().Be(1, "the console's address is in the link and nowhere else");
        cut.FindAll("img, script, link, iframe, object, embed")
            .Should().BeEmpty("the dashboard loads nothing, from the console's site or from anywhere else");
    }

    // ── 4. It sends nothing: the network ────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rendering_and_refreshing_with_the_link_on_make_no_request(bool metricsFromDependencyInjection)
    {
        var spy = new SpyHandler();
        Services.AddSingleton(new HttpClient(spy) { BaseAddress = new Uri("https://app.example/") });
        Services.AddSingleton<IHttpClientFactory>(new SpyFactory(spy));

        IRenderedComponent<MentorDashboard> cut;
        if (metricsFromDependencyInjection)
        {
            // Blazor Server: the dashboard reads IMentorMetrics in the process.
            Services.AddSingleton<IMentorMetrics>(new FixedMetrics(Snapshot()));
            cut = Render<MentorDashboard>(p => p.Add(c => c.ShowConsoleLink, true));
        }
        else
        {
            // WebAssembly: the host passes the snapshot it fetched.
            cut = RenderDash(showConsoleLink: true);
        }

        cut.WaitForAssertion(() => cut.FindAll("a").Should().ContainSingle());
        cut.Find(".bm-dash__controls .bm-btn").Click();   // Refresh

        cut.FindAll("a").Should().ContainSingle("the line is still there after a refresh");
        spy.Requests.Should().Be(0, "the dashboard sends nothing, with the link on as with it off");
    }

    // ── 5. The dashboard's language ─────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_line_speaks_the_dashboards_language(bool languageFromParameter)
    {
        IRenderedComponent<MentorDashboard> cut;
        if (languageFromParameter)
        {
            // WebAssembly: no MentorAgent DI, the host passes the language.
            cut = RenderDash(showConsoleLink: true, language: MentorLanguage.Italian);
        }
        else
        {
            // Blazor Server: the localizer from DI follows the options.
            Widget.Language = MentorLanguage.Italian;
            cut = RenderDash(showConsoleLink: true);
        }

        var link = cut.Find("a");
        link.TextContent.Trim().Should().Be("Informazioni sulla console");
        link.ParentElement!.TextContent.Should().Contain("Questo cruscotto mostra una sola applicazione; la console le mostra tutte.");
        cut.Markup.Should().NotContain(EnglishLink).And.NotContain(EnglishSentence);
    }

    // ── 6. No figures, no line ──────────────────────────────────────────────────

    [Fact]
    public void With_no_figures_there_is_no_link_even_when_it_is_on()
    {
        // No Snapshot and no IMentorMetrics: the WebAssembly dashboard before its first fetch.
        var cut = Render<MentorDashboard>(p => p.Add(c => c.ShowConsoleLink, true));

        cut.FindAll(".bm-dash--empty").Should().ContainSingle();
        cut.FindAll("a").Should().BeEmpty();
        cut.Markup.Should().NotContain("docs.mentoragent.net").And.NotContain(EnglishSentence);
    }

    // ── 7. Ten languages, "console" in each, no product's name ─────────────────

    // A name next to the console's word, before it or after it ("the X console", "la console X"). The text's own first
    // word is not a name: "O konsoli" starts with a capital.
    private static readonly Regex LatinNameNextToConsole = new(
        @"(?<!^)\b\p{Lu}\p{L}*\s+(?:console|consola|Konsole|konsol[ai])\b|\b(?:console|consola|Konsole|konsol[ai])\s+\p{Lu}",
        RegexOptions.CultureInvariant);

    private static readonly Regex CjkNameNextToConsole = new(
        @"[A-Za-z]\s*(?:コンソール|控制台)|(?:コンソール|控制台)\s*[A-Za-z]",
        RegexOptions.CultureInvariant);

    [Theory]
    [InlineData(MentorLanguage.English, "console")]
    [InlineData(MentorLanguage.Italian, "console")]
    [InlineData(MentorLanguage.French, "console")]
    [InlineData(MentorLanguage.German, "Konsole")]
    [InlineData(MentorLanguage.Spanish, "consola")]
    [InlineData(MentorLanguage.Portuguese, "consola")]
    [InlineData(MentorLanguage.Dutch, "console")]
    [InlineData(MentorLanguage.Polish, "konsoli")]
    [InlineData(MentorLanguage.Japanese, "コンソール")]
    [InlineData(MentorLanguage.Chinese, "控制台")]
    public void In_every_language_the_line_says_console_and_names_no_product(MentorLanguage language, string console)
    {
        var loc = new MentorLocalizer(language);
        var sentence = loc.Get("dash.console");
        var link = loc.Get("dash.consolelink");

        sentence.Should().NotBe("dash.console");
        link.Should().NotBe("dash.consolelink");
        if (language != MentorLanguage.English)
        {
            sentence.Should().NotBe(EnglishSentence, "a missing translation falls back to English");
            link.Should().NotBe(EnglishLink);
        }

        link.Should().Contain(console, "the link says where it leads, in the reader's language");
        foreach (var text in new[] { sentence, link })
        {
            LatinNameNextToConsole.IsMatch(text).Should().BeFalse($"\"{text}\" puts a name next to the console");
            CjkNameNextToConsole.IsMatch(text).Should().BeFalse($"\"{text}\" puts a name next to the console");
        }
    }

    // ── Fakes ───────────────────────────────────────────────────────────────────

    /// <summary>Counts every request any HttpClient of the test makes.</summary>
    private sealed class SpyHandler : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class SpyFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FixedMetrics(MentorMetricsSnapshot snapshot) : IMentorMetrics
    {
        public void RecordTurn() { }
        public void RecordServed() { }
        public void RecordError() { }
        public void RecordGuardrailBlock() { }
        public void RecordToolCall(string toolName) { }
        public MentorMetricsSnapshot GetSnapshot() => snapshot;
        public void Reset() { }
    }
}
