using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Pages;

/// <summary>
/// Story 2036 (<c>page.navigate-routes</c>) — with <see cref="MentorAutoMentorOptions.NavigateToRoutes"/> on,
/// <c>navigate_to</c>, the pages of the instructions, "Sections" and the pages of the classifier offer the host's pages
/// read from the routes besides those with <c>[MentorPage]</c>, for the user of the session; with it off, all is as in
/// 1.5.0. The pages are emitted into an assembly of their own, so no page written for another suite is offered here.
/// </summary>
[Trait("Rule", "page.navigate-routes")]
public sealed class RoutePagesTests
{
    // ── The pages of a test application ──────────────────────────────────────────

    /// <summary>A page of the application: its route, its component's name and what the router reads on it.</summary>
    internal sealed record P(string Route, string Type, string? Roles = null, string? Policy = null, bool Anonymous = false);

    /// <summary>
    /// The pages, as components with <c>@page</c> in an assembly of their own, loaded as an application's is: the
    /// directory reads its exported types, which an assembly still being built does not give.
    /// </summary>
    internal static Assembly Emit(params P[] pages)
    {
        var name = "Mentor.Routes." + Guid.NewGuid().ToString("N");
        var path = Path.Combine(Path.GetTempPath(), "mentor-routes-" + Guid.NewGuid().ToString("N"), name + ".dll");
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var module = assembly.DefineDynamicModule(name);
        foreach (var page in pages)
        {
            var type = module.DefineType("Routes.Pages." + page.Type,
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class, typeof(ComponentBase));
            type.DefineDefaultConstructor(MethodAttributes.Public);
            type.SetCustomAttribute(new CustomAttributeBuilder(typeof(RouteAttribute).GetConstructor([typeof(string)])!, [page.Route]));
            if (page.Roles is not null)
                type.SetCustomAttribute(new CustomAttributeBuilder(typeof(AuthorizeAttribute).GetConstructor(Type.EmptyTypes)!, [],
                    [typeof(AuthorizeAttribute).GetProperty(nameof(AuthorizeAttribute.Roles))!], [page.Roles]));
            if (page.Policy is not null)
                type.SetCustomAttribute(new CustomAttributeBuilder(typeof(AuthorizeAttribute).GetConstructor([typeof(string)])!, [page.Policy]));
            if (page.Anonymous)
                type.SetCustomAttribute(new CustomAttributeBuilder(typeof(AllowAnonymousAttribute).GetConstructor(Type.EmptyTypes)!, []));
            type.CreateType();
        }
        assembly.Save(path);
        return new AssemblyLoadContext(name).LoadFromAssemblyPath(path);
    }

    private static MentorPageDirectory Directory(Assembly pages, string? manifest = null, bool observe = false)
    {
        var options = new MentorOptions { AppName = "Routes", ScanAssemblies = [] };
        options.AutoMentor.Enabled = true;
        options.AutoMentor.ObservePages = observe;
        options.AutoMentor.PageAssemblies = [pages];
        return new MentorPageDirectory(Microsoft.Extensions.Options.Options.Create(options), NullLogger<MentorPageDirectory>.Instance)
        {
            OpenManifest = () => manifest is null ? null : new MemoryStream(Encoding.UTF8.GetBytes(manifest)),
        };
    }

    private static MentorAutoMentorOptions On(Action<MentorAutoMentorOptions>? configure = null)
    {
        var auto = new MentorAutoMentorOptions { Enabled = true, NavigateToRoutes = true };
        configure?.Invoke(auto);
        return auto;
    }

    private static IServiceProvider Authorization(Action<AuthorizationOptions>? configure = null)
        => new ServiceCollection().AddLogging().AddAuthorizationCore(o => configure?.Invoke(o)).BuildServiceProvider();

    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    private static ClaimsPrincipal SignedIn(params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "u-1"), new(ClaimTypes.Name, "u-1") };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Test"));
    }

    private static Task<IReadOnlyList<PageDiscoveryInfo>> OfferedAsync(
        MentorPageDirectory directory, MentorAutoMentorOptions? auto = null, ClaimsPrincipal? user = null,
        IServiceProvider? services = null, ILogger? logger = null, IReadOnlyList<PageDiscoveryInfo>? declared = null)
        => MentorRoutePages.PagesToOfferAsync(declared ?? [], directory, auto ?? On(), user ?? Anonymous,
            services ?? Authorization(), logger ?? NullLogger.Instance, CancellationToken.None);

    private static IEnumerable<string> Routes(IEnumerable<PageDiscoveryInfo> pages) => pages.Select(p => p.Url);

    private static ILogger Logger(TestLogCollector logs) => new TestLoggerProvider(logs).CreateLogger("Routes");

    private static int Debugs(TestLogCollector logs, string rule)
        => logs.Records.Count(r => r.Level == LogLevel.Debug && r.Message.Contains(rule, StringComparison.Ordinal));

    // ── Which pages ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_hosts_pages_without_parameters_are_offered_in_the_order_of_their_routes_with_their_names_in_words()
    {
        var directory = Directory(Emit(
            new P("/reports/monthly", "MonthlyReport"),
            new P("/orders/{id:int}", "OrderDetails"),     // C3: a route with parameters
            new P("/catalog/{*path}", "CatalogBrowser"),
            new P("/order-list", "OrderList")));

        var offered = await OfferedAsync(directory);

        Routes(offered).Should().Equal("/order-list", "/reports/monthly");
        offered[0].Should().Be(new PageDiscoveryInfo("/order-list", "Order list", null, HasUIActions: false,
            ReadyTimeout: MentorRoutePages.DefaultReadyTimeout, FromRoute: true));
        MentorRoutePages.DefaultReadyTimeout.Should().Be(2000, "as long as a [MentorPage]'s");
    }

    [Fact]
    public async Task A_page_for_Admins_is_offered_to_an_Admin_and_not_to_a_user_without_the_role()
    {
        var directory = Directory(Emit(new P("/admin", "AdminPage", Roles: "Admin"), new P("/home", "HomePage")));

        Routes(await OfferedAsync(directory, user: SignedIn("Sales"))).Should().Equal("/home");
        Routes(await OfferedAsync(directory, user: Anonymous)).Should().Equal("/home");
        Routes(await OfferedAsync(directory, user: SignedIn("Admin"))).Should().Equal("/admin", "/home");
    }

    [Fact]
    public async Task A_page_whose_policy_cannot_be_evaluated_is_left_out_and_the_log_says_so_once()
    {
        var directory = Directory(Emit(
            new P("/audit", "AuditPage", Policy: "NotRegistered"),
            new P("/billing", "BillingPage", Policy: "NotRegistered"),
            new P("/home", "HomePage")));
        var logs = new TestLogCollector();

        Routes(await OfferedAsync(directory, user: SignedIn("Admin"), logger: Logger(logs))).Should().Equal("/home");
        Routes(await OfferedAsync(directory, user: SignedIn("Admin"), logger: Logger(logs))).Should().Equal("/home");

        Debugs(logs, "page.navigate-policy").Should().Be(1, "written once for the directory, not for each page or session");
        logs.Records.Should().NotContain(r => r.Message.Contains("/audit", StringComparison.Ordinal)
                                              || r.Message.Contains("NotRegistered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_page_with_Authorize_and_no_authorization_services_is_left_out()
    {
        var directory = Directory(Emit(new P("/admin", "AdminPage", Roles: "Admin"), new P("/home", "HomePage")));

        Routes(await OfferedAsync(directory, user: SignedIn("Admin"), services: new ServiceCollection().BuildServiceProvider()))
            .Should().Equal(["/home"], "what cannot be evaluated is not offered; a page with neither attribute is the router's to open");
    }

    [Fact]
    public async Task A_page_under_a_prefix_of_NavigationExclude_is_left_out_segment_by_segment()
    {
        var directory = Directory(Emit(
            new P("/admin", "AdminHome"), new P("/admin/users", "UserList"), new P("/administration", "Administration"),
            new P("/Internal/Tools", "InternalTools"), new P("/home", "HomePage")));

        var offered = await OfferedAsync(directory, On(a => a.NavigationExclude = ["admin/", " /internal ", ""]));

        Routes(offered).Should().Equal(["/administration", "/home"],
            "a prefix covers its route and those under it, without case, and not a longer segment");
    }

    [Fact]
    public async Task The_Identity_pages_are_left_out_unless_the_application_empties_the_list_in_code()
    {
        var directory = Directory(Emit(
            new P("/Account/Login", "Login"), new P("/Account/Manage/Email", "Email"), new P("/Accounts", "AccountList")));

        Routes(await OfferedAsync(directory)).Should().Equal("/Accounts");
        new MentorAutoMentorOptions().NavigationExclude.Should().BeNull("the default is applied when the list is read, so a binder never adds to it");
        MentorAutoMentorOptions.DefaultNavigationExclude.Should().Equal("/Account");

        Routes(await OfferedAsync(directory, On(a => a.NavigationExclude = ["/Reports"])))
            .Should().Equal(["/Account/Login", "/Account/Manage/Email", "/Accounts"], "a list of the application replaces the default");
        Routes(await OfferedAsync(directory, On(a => a.NavigationExclude = [])))
            .Should().HaveCount(3, "an empty list in code excludes nothing, Identity included");
    }

    [Fact]
    public async Task A_page_only_the_manifest_has_is_left_out()
    {
        var directory = Directory(Emit(new P("/home", "HomePage")),
            manifest: """{ "version": 1, "pages": [ { "route": "/shop/cart", "elements": [] } ] }""");
        directory.Pages().Should().Contain(p => p.Route == "/shop/cart", "the manifest's page is in the directory");

        Routes(await OfferedAsync(directory)).Should().Equal("/home");
    }

    [Fact]
    public async Task A_page_only_the_browsers_saw_is_left_out()
    {
        var directory = Directory(Emit(new P("/home", "HomePage")), observe: true);
        directory.Report([new PageRouteInfo { Route = "/seen/only", Component = "Shop.Pages.SeenOnly" }]);
        directory.Observe("/seen/only", [new PageObservedElement { Element = "button", Label = "Save", Type = "button", Selector = "#save" }],
            viewer: 1, report: 1, oneUser: true);
        directory.Pages().Should().Contain(p => p.Route == "/seen/only");

        Routes(await OfferedAsync(directory)).Should().Equal(["/home"], "the server has no type for it: nothing says who may open it");
    }

    [Fact]
    public async Task The_pages_of_a_WebAssembly_client_are_left_out_and_what_it_sends_is_as_in_150()
    {
        var directory = Directory(Emit(new P("/home", "HomePage")));
        directory.Report([new PageRouteInfo { Route = "/shop/cart", Component = "Shop.Client.Pages.Cart" }]);

        directory.Pages().Single(p => p.Route == "/shop/cart").Origin.Should().Be(MentorPageDirectory.PageOrigin.Client);
        Routes(await OfferedAsync(directory)).Should().Equal("/home");

        // C4 — the protocol does not change: a 1.5.0 client sends the same pages, and the catalogue gives the same fields.
        typeof(PageRouteInfo).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(["Route", "Component"]);
        typeof(MentorPageInfo).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            ["Route", "Component", "Coverage", "ScannedAt", "Elements"]);
    }

    [Fact]
    public async Task A_page_with_MentorPage_is_left_to_its_attribute()
    {
        var directory = Directory(Emit(new P("/orders", "OrdersPage"), new P("/home", "HomePage")));
        PageDiscoveryInfo declared = new("/Orders/", "Orders", "List and manage customer orders", true, 500);

        Routes(await OfferedAsync(directory, declared: [declared])).Should().Equal("/home");
    }

    [Fact]
    public async Task With_the_option_or_the_AutoMentor_off_or_no_room_no_page_is_offered()
    {
        var directory = Directory(Emit(new P("/home", "HomePage")));

        (await OfferedAsync(directory, On(a => a.NavigateToRoutes = false))).Should().BeEmpty();
        (await OfferedAsync(directory, On(a => a.Enabled = false))).Should().BeEmpty();
        (await OfferedAsync(directory, On(a => a.NavigationLimit = 0))).Should().BeEmpty();
        (await OfferedAsync(directory, On(a => a.NavigationLimit = -3))).Should().BeEmpty("a limit under 0 reads as 0");
    }

    // ── The fallback policy (R2 = A) ─────────────────────────────────────────────

    [Fact]
    public async Task A_page_with_neither_attribute_follows_the_fallback_policy_and_AllowAnonymous_opens_it_to_all()
    {
        var directory = Directory(Emit(new P("/home", "HomePage"), new P("/welcome", "WelcomePage", Anonymous: true),
            new P("/admin", "AdminPage", Roles: "Admin")));
        var services = Authorization(o => o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        Routes(await OfferedAsync(directory, user: Anonymous, services: services)).Should().Equal("/welcome");
        Routes(await OfferedAsync(directory, user: SignedIn(), services: services)).Should().Equal("/home", "/welcome");
        Routes(await OfferedAsync(directory, user: SignedIn("Admin"), services: services)).Should().Equal("/admin", "/home", "/welcome");
        Routes(await OfferedAsync(directory, user: Anonymous)).Should().Equal(["/home", "/welcome"], "with no fallback policy");
    }

    // ── The limit (C5) ───────────────────────────────────────────────────────────

    [Fact]
    public async Task With_60_pages_the_first_40_in_the_order_of_their_routes_are_offered_and_the_log_says_so_once()
    {
        var directory = Directory(Emit([.. Enumerable.Range(0, 60).Select(i => new P($"/p{i:00}", $"Page{i:00}"))]));
        var logs = new TestLogCollector();

        var offered = await OfferedAsync(directory, logger: Logger(logs));
        await OfferedAsync(directory, logger: Logger(logs));

        Routes(offered).Should().Equal(Enumerable.Range(0, 40).Select(i => $"/p{i:00}"));
        Debugs(logs, "page.navigate-limit").Should().Be(1);
        Routes(await OfferedAsync(directory, On(a => a.NavigationLimit = 5))).Should().HaveCount(5);
    }

    // ── Names and prefixes ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("OrderList", "Order list")]
    [InlineData("HTMLReportPage", "HTML report page")]
    [InlineData("Page2Go", "Page2 go")]
    [InlineData("My_Orders", "My orders")]
    [InlineData("Home", "Home")]
    [InlineData("___", "Page")]
    public void The_name_of_a_page_is_its_components_name_in_words(string type, string name)
        => MentorRoutePages.NameOf(Emit(new P("/x", type)).GetExportedTypes().Single()).Should().Be(name);

    [Fact]
    public void A_long_name_is_cut_at_60_characters()
    {
        var name = MentorRoutePages.NameOf(Emit(new P("/x", string.Concat(Enumerable.Repeat("Order", 20)))).GetExportedTypes().Single());

        name.Length.Should().BeLessThanOrEqualTo(MentorRoutePages.MaxName);
        name.Should().StartWith("Order order").And.NotEndWith(" ");
    }

    [Theory]
    [InlineData("/Account/Login", "/Account", true)]
    [InlineData("/account", "/Account", true)]
    [InlineData("/Account/", "/Account", true)]
    [InlineData("/Accounts", "/Account", false)]
    [InlineData("/home", "/", true)]
    [InlineData("/home", "/Account", false)]
    public void A_prefix_covers_its_route_and_those_under_it(string route, string prefix, bool under)
        => MentorRoutePages.Under(route, prefix).Should().Be(under);

    // ── The configuration binder ─────────────────────────────────────────────────

    private sealed class ListWithADefault
    {
        public string[] NavigationExclude { get; set; } = ["/Account"];
    }

    [Fact]
    public void The_binder_adds_to_a_list_it_finds_so_NavigationExclude_starts_null()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mentor:AutoMentor:NavigationExclude:0"] = "/Admin",
        }).Build();

        // Why the default is not written on the property: the binder would add to it, and /Account could never go.
        var probe = new ListWithADefault();
        configuration.GetSection("Mentor:AutoMentor").Bind(probe);
        probe.NavigationExclude.Should().Equal("/Account", "/Admin");

        var options = new MentorOptions { AppName = "x", ScanAssemblies = [] };
        configuration.GetSection("Mentor").Bind(options);
        options.AutoMentor.NavigationExclude.Should().Equal(["/Admin"], "a list in the configuration replaces the default");
    }

    [Fact]
    public void An_empty_list_in_appsettings_leaves_the_default()
    {
        var json = """{ "Mentor": { "AutoMentor": { "NavigationExclude": [] } } }""";
        var configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();

        var options = new MentorOptions { AppName = "x", ScanAssemblies = [] };
        configuration.GetSection("Mentor").Bind(options);

        (options.AutoMentor.NavigationExclude is not { Length: > 0 }).Should().BeTrue(
            "the binder gives nothing for an empty array, so the list read is the default: from appsettings it is replaced, not emptied");
    }

    // ── In a session ─────────────────────────────────────────────────────────────

    private static MentorHostFixture Host(Assembly pages, bool autoMentor = true, bool routes = true,
        Action<MentorOptions>? configure = null, Action<IServiceCollection>? configureServices = null, bool withEmbeddings = false)
        => MentorHostFixture.Create(o =>
        {
            o.MemoryAutoCapture = false;
            o.AutoMentor.Enabled = autoMentor;
            o.AutoMentor.PageAssemblies = [pages];
            o.AutoMentor.NavigateToRoutes = routes;
            configure?.Invoke(o);
        }, configureServices, withEmbeddings: withEmbeddings);

    private static string Instructions(MentorHostFixture host) => host.Chat!.Calls.Last(c => c.Tools.Count > 0).Instructions ?? "";

    /// <summary>The block «## Application Pages» of the instructions, up to the next block.</summary>
    private static string PagesBlock(string instructions)
    {
        var start = instructions.IndexOf("## Application Pages", StringComparison.Ordinal);
        if (start < 0) return "";
        var end = instructions.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        return end < 0 ? instructions[start..] : instructions[start..end];
    }

    private static DiscoveryResult? SessionPages(MentorHostFixture host)
        => (DiscoveryResult?)typeof(MentorOrchestrator).GetField("_discoveryResult", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(host.Get<MentorOrchestrator>());

    /// <summary>The scope the refusal and the hosted-tool gate are given, with its «Sections».</summary>
    private static string Sections(MentorHostFixture host)
        => (string)typeof(MentorOrchestrator).GetMethod("BuildApplicationScope", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(host.Get<MentorOrchestrator>(), [SessionPages(host)])!;

    private static IReadOnlyList<string> ClassifierPages(MentorHostFixture host)
        => (IReadOnlyList<string>)typeof(MentorOrchestrator).GetField("_classifierPages", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(host.Get<MentorOrchestrator>())!;

    private static string Results(MentorHostFixture host) => string.Join("\n", host.Chat!.Calls
        .SelectMany(c => c.Messages).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
        .Select(r => System.Text.RegularExpressions.Regex.Unescape(r.Result?.ToString() ?? "")));

    private sealed record Seen(string Pages, string Sections, string Classifier, string NavigateTo);

    /// <summary>What a session shows of its pages: the instructions, «Sections», the classifier and <c>navigate_to</c>.</summary>
    private static async Task<Seen> SeenAsync(MentorHostFixture host, string url)
    {
        // The request classifier, when the options ask it, is the same model without tools: it answers OTHER, so the turn
        // runs as it would without it; the coordinator calls navigate_to, then answers. One answer is left over without it.
        ChatResponse Answer(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
        {
            if (options?.Tools is not { Count: > 0 })
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, RequestClassifier.Other));
            if (!messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any())
                return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("call-" + Guid.NewGuid().ToString("N"), "navigate_to", new Dictionary<string, object?> { ["url"] = url })]));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }
        for (var i = 0; i < 3; i++) host.Chat!.Respond(Answer);

        await host.RunTurnAsync("take me there");
        return new Seen(PagesBlock(Instructions(host)), Sections(host), string.Join("\n", ClassifierPages(host)), Results(host));
    }

    private static Action<MentorOptions> Classifier => o =>
    {
        o.EnableToolFiltering = true;
        o.RequireActionForChangeRequests = true;
    };

    [Fact]
    public async Task With_the_option_off_the_pages_sections_classifier_and_navigate_to_are_as_in_150_with_or_without_the_AutoMentor()
    {
        var pages = Emit(new P("/order-list", "OrderList"), new P("/home", "HomePage"));

        await using var without = Host(pages, autoMentor: false, routes: false, configure: Classifier, withEmbeddings: true);
        await using var off = Host(pages, autoMentor: true, routes: false, configure: Classifier, withEmbeddings: true);
        await using var on = Host(pages, autoMentor: true, routes: true, configure: Classifier, withEmbeddings: true);

        var before = await SeenAsync(without, "/order-list");
        (await SeenAsync(off, "/order-list")).Should().Be(before);

        before.Pages.Should().Contain("- Orders (/orders)").And.NotContain("/order-list");
        before.Sections.Should().Contain("Sections: Orders, Reports");
        before.Classifier.Should().Contain("(/orders)").And.NotContain("/order-list");
        before.NavigateTo.Should().Contain("'/order-list' not found");

        (await SeenAsync(on, "/order-list")).Should().NotBe(before, "the option on is what changes them");
    }

    [Fact]
    public async Task With_the_option_on_a_page_from_the_routes_is_reached_with_navigate_to_and_listed_with_its_name_and_route()
    {
        await using var host = Host(Emit(new P("/order-list", "OrderList")), configure: Classifier, withEmbeddings: true);

        var seen = await SeenAsync(host, "/order-list");

        seen.Pages.Should().Contain("- Order list (/order-list)");
        seen.Sections.Should().Contain("Sections: Orders, Reports, Order list");
        seen.Classifier.Should().Contain("Order list (/order-list)");
        seen.NavigateTo.Should().NotContain("not found");
        host.Logs.Records.Should().Contain(r => r.Message.Contains("Navigating to /order-list", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_page_that_also_has_MentorPage_is_listed_once_with_the_attributes_texts()
    {
        await using var host = Host(Emit(new P("/orders", "OrdersRoutePage"), new P("/order-list", "OrderList")));
        host.Chat!.Say("ok");

        await host.RunTurnAsync("ciao");

        var block = PagesBlock(Instructions(host));
        block.Should().Contain("- Orders (/orders) — List and manage customer orders");
        block.Split('\n').Count(l => l.Contains("(/orders)", StringComparison.Ordinal)).Should().Be(1);
        block.Should().NotContain("Orders route page");
    }

    [Fact]
    public async Task A_page_navigate_to_cannot_reach_is_not_found_with_the_pages_of_the_session()
    {
        await using var host = Host(Emit(new P("/order-list", "OrderList"), new P("/Account/Login", "Login")));

        var seen = await SeenAsync(host, "/Account/Login");

        seen.NavigateTo.Should().Contain("'/Account/Login' not found").And.Contain("Available: /orders, /reports, /order-list");
    }

    [Fact]
    public async Task With_60_pages_the_session_offers_40_of_them_and_every_MentorPage()
    {
        await using var host = Host(Emit([.. Enumerable.Range(0, 60).Select(i => new P($"/p{i:00}", $"Page{i:00}"))]));
        host.Chat!.Say("ok");

        await host.RunTurnAsync("ciao");

        var lines = PagesBlock(Instructions(host)).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith("- ", StringComparison.Ordinal)).ToList();
        lines.Should().HaveCount(42);
        lines.Should().Contain(l => l.StartsWith("- Orders (/orders)", StringComparison.Ordinal))
            .And.Contain(l => l.StartsWith("- Reports (/reports)", StringComparison.Ordinal))
            .And.Contain("- Page39 (/p39)").And.NotContain("- Page40 (/p40)");
        host.Logs.Records.Count(r => r.Message.Contains("page.navigate-limit", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    [Trait("RuntimeOption", "AutoMentor.NavigateToRoutes")]
    public async Task The_pages_from_the_routes_turned_on_while_the_application_runs_apply_to_the_next_session()
    {
        await using var host = Host(Emit(new P("/order-list", "OrderList")), routes: false);
        host.Chat!.SayRepeatedly("ok", 4);

        await host.RunTurnAsync("ciao");
        PagesBlock(Instructions(host)).Should().NotContain("/order-list");

        host.Options.AutoMentor.NavigateToRoutes = true;
        await using (var session = host.Get<IServiceScopeFactory>().CreateAsyncScope())
            await session.ServiceProvider.GetRequiredService<IMentorOrchestrator>().SendMessageAsync("ciao");

        PagesBlock(Instructions(host)).Should().Contain("- Order list (/order-list)");
    }

    // ── The recipes of the page reached (C6) ─────────────────────────────────────

    private sealed class IdleRunner : IMentorRecipeRunner
    {
        public Task<MentorRecipeOutcome> RunAsync(IReadOnlyList<MentorRecipeStepCall> steps, CancellationToken ct)
            => Task.FromResult(new MentorRecipeOutcome(true, steps.Count, null));
    }

    internal static MentorRecipe Recipe(string name, string route) => new()
    {
        Name = name,
        Description = "A recipe of " + route,
        Route = route,
        Steps = [new(MentorRecipeStepKind.Click, "#go")],
    };

    private static MentorHostFixture RecipeHost()
    {
        var host = Host(Emit(new P("/r/grid", "GridPage"), new P("/r/form", "FormPage")),
            configureServices: s => s.AddScoped<IMentorRecipeRunner>(_ => new IdleRunner()));
        host.Get<MentorRecipeRegistry>().Add(Recipe("create_order", "/r/form"));
        host.Get<MentorRecipeRegistry>().Add(Recipe("open_grid_order", "/r/grid"));
        host.Navigation.StartAt("r/form");
        return host;
    }

    /// <summary>
    /// The browser says it went to the page <paramref name="ms"/> later, as Blazor Server's LocationChanged does after
    /// NavigateTo. On a thread of its own: through the thread pool, which a full gate keeps busy with other tests, it could
    /// answer after navigate_to's 2 seconds, a slow machine and not a slow browser (BUG-308, again in the 1.8.0 gate).
    /// </summary>
    private static void BrowserShowsLater(MentorHostFixture host, int ms) =>
        host.Get<IMentorStateService>().OnNavigationRequested += url => new Thread(() =>
        {
            Thread.Sleep(ms);
            host.Navigation.Arrive(url);
        }) { IsBackground = true }.Start();

    [Fact]
    public async Task Navigating_to_a_page_from_the_routes_with_a_recipe_waits_for_the_browser_so_the_next_request_offers_its_recipe()
    {
        await using var host = RecipeHost();
        BrowserShowsLater(host, 300);
        host.Chat!.CallTool("navigate_to", new { url = "/r/grid" }).Say("Here is the grid.");

        await host.RunTurnAsync("open the grid");

        // First: a red that is the wait's time says so, not "the recipe of the page left" (BUG-308).
        host.Logs.HasWarning("did not show").Should().BeFalse(host.Logs.WarningText);
        host.Chat.Calls[0].ToolNames.Should().Contain("create_order").And.NotContain("open_grid_order");
        host.Chat.Calls[1].ToolNames.Should().Contain("open_grid_order").And.NotContain("create_order",
            "the next request offers the recipe of the page reached, not those of the page left");
    }

    [Fact]
    public async Task A_browser_that_never_shows_the_page_costs_its_wait_and_a_warning_and_the_turn_goes_on()
    {
        await using var host = RecipeHost();
        host.Chat!.CallTool("navigate_to", new { url = "/r/grid" }).Say("Here is the grid.");

        await host.RunTurnAsync("open the grid");

        host.Logs.HasWarning("The browser did not show /r/grid in time").Should().BeTrue(host.Logs.WarningText);
        host.Chat.Calls.Should().HaveCount(2);
    }

    /// <summary>
    /// C6 on Blazor Server, in a browser: the navigation asked goes to the browser, as the widget sends it, and the circuit
    /// learns the new page only when the browser tells it. Without the wait the next request offered the recipe of the
    /// page left.
    /// </summary>
    [BrowserFact]
    public async Task In_the_browser_a_page_from_the_routes_offers_its_recipe_at_the_request_after_navigate_to()
    {
        var pages = Emit(new P("/recipes/grid", "OrdersGrid"));
        await using var site = await RecipeBrowserTests.OpenAsync(Recipe("create_order", "/recipes/form"), configure: o =>
        {
            o.AutoMentor.Enabled = true;
            o.AutoMentor.PageAssemblies = [pages];
            o.AutoMentor.NavigateToRoutes = true;
        });
        site.App.Services.GetRequiredService<MentorRecipeRegistry>().Add(Recipe("open_grid_order", "/recipes/grid"));
        site.Circuit.GetRequiredService<IMentorStateService>().OnNavigationRequested += url => _ = Task.Run(() =>
            site.Browser.EvaluateAsync($"Blazor.navigateTo('{url}?run={site.Run}')", CancellationToken.None));
        site.Chat.CallTool("navigate_to", new { url = "/recipes/grid" }).Say("Here is the grid.");

        await RecipeBrowserTests.TurnAsync(site, "open the orders grid");

        site.Chat.Calls[0].ToolNames.Should().Contain("create_order").And.NotContain("open_grid_order");
        site.Chat.Calls[1].ToolNames.Should().Contain("open_grid_order").And.NotContain("create_order",
            "the request after navigate_to offers the recipe of the page reached, not that of the page left");
        site.Logs.HasWarning("did not show").Should().BeFalse(site.Logs.WarningText);
    }
}
