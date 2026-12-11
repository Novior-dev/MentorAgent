using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Novior.MentorAgent.Extensions;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Novior.MentorAgent.Tests.Federation;

/// <summary>
/// A stateful MCP session belongs to the user who opened it (BUG-296, GHSA-x863-g495-4cjc). <c>ModelContextProtocol.AspNetCore</c>
/// before 2.3.1 told users apart only by a <see cref="ClaimTypes.NameIdentifier"/>, <c>sub</c> or <see cref="ClaimTypes.Upn"/>
/// claim, and took two signed-in users with none of them — Windows authentication's shape, or an API-key scheme's — for
/// the same user: one who learned the other's <c>Mcp-Session-Id</c> could list and call tools in that session, read its
/// stream and end it. From 2.3.1 the SDK refuses such a user a session with a 403, and checks the claim's type, value and
/// issuer on every request.
///
/// <para>
/// What MentorAgent decides per request never moved with the session: the roles come from the caller of each request
/// (<see cref="MentorOptions.McpCallerPrincipal"/>), so a stranger in the session still had only his own. The session
/// itself — its stream, its end — did.
/// </para>
/// </summary>
public sealed class McpSessionOwnershipTests
{
    private const string Initialize =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"tests","version":"1"}}}""";
    private const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
    private const string ToolsList = """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""";

    /// <summary>
    /// Alice is the fixture's principal and holds Admin; <c>export_ledger</c> is Admin-only. Anybody else is a caller
    /// named in <see cref="ServerAppFactory.AsUserHeader"/>, signed in with no role and with the same claim shape.
    /// </summary>
    private static Task<ServerAppFactory> CreateAsync(string idClaimType, Action<IServiceCollection>? services = null)
        => ServerAppFactory.CreateAsync(
        userId: "alice",
        roles: ["Admin"],
        idClaimTypes: [idClaimType],
        configure: o => o.McpServerEnabled = true,
        configureServices: s =>
        {
            // The README's recipe for an ASP.NET Core host: the roles of each request are its caller's.
            s.AddHttpContextAccessor();
            s.AddOptions<MentorOptions>().Configure<IHttpContextAccessor>(
                (o, http) => o.McpCallerPrincipal = () => http.HttpContext?.User);
            services?.Invoke(s);
        },
        mapEndpoints: e => e.MapMentorAgentMcp());

    [Fact]
    public async Task Two_users_signed_in_without_a_stable_id_do_not_share_one_session()
    {
        // Windows authentication's shape: a name, and no NameIdentifier, sub or UPN.
        await using var app = await CreateAsync(ClaimTypes.Name);

        using var aliceOpens = await PostAsync(app, Initialize, sessionId: null, asUser: null);
        var aliceSession = SessionIdOf(aliceOpens);
        if (aliceSession is null)
        {
            // The SDK opens no session for such a user, so there is none for Bob to share.
            aliceOpens.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a user refused a session has none to lose");
            return;
        }
        (await PostAsync(app, Initialized, aliceSession, asUser: null)).Dispose();

        // Bob signs in on his own and presents Alice's session id: the advisory's attack.
        using var bobLists = await PostAsync(app, ToolsList, aliceSession, asUser: "bob");
        var bobSaw = await bobLists.Content.ReadAsStringAsync();
        using var bobEnds = await DeleteAsync(app, aliceSession, asUser: "bob");

        using (new AssertionScope())
        {
            bobSaw.Should().NotContain("export_ledger",
                "the roles are decided for the caller of each request, never taken from the session");
            bobLists.IsSuccessStatusCode.Should().BeFalse(
                $"Bob must not list tools in Alice's session (he got {(int)bobLists.StatusCode}: {bobSaw})");
            bobEnds.IsSuccessStatusCode.Should().BeFalse(
                $"Bob must not end Alice's session (he got {(int)bobEnds.StatusCode})");
        }
    }

    [Fact]
    public async Task A_user_signed_in_without_a_stable_id_is_refused_a_session_and_told_which_claim_is_missing()
    {
        await using var app = await CreateAsync(ClaimTypes.Name);

        using var opens = await PostAsync(app, Initialize, sessionId: null, asUser: null);
        var body = await opens.Content.ReadAsStringAsync();

        opens.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the SDK fails closed rather than binding the session to nobody in particular");
        SessionIdOf(opens).Should().BeNull();
        JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("message").GetString()
            .Should().Contain("NameIdentifier", "the answer names the claims that would let the user in");
    }

    [Theory]
    [InlineData(ClaimTypes.NameIdentifier)]   // cookies, ASP.NET Core Identity, JwtBearer with its default claim mapping
    [InlineData("sub")]                       // JwtBearer with MapInboundClaims = false
    [InlineData(ClaimTypes.Upn)]
    public async Task With_a_stable_id_only_the_owner_uses_and_ends_the_session(string idClaimType)
    {
        await using var app = await CreateAsync(idClaimType);

        using var aliceOpens = await PostAsync(app, Initialize, sessionId: null, asUser: null);
        var aliceSession = SessionIdOf(aliceOpens);
        aliceSession.Should().NotBeNullOrEmpty($"a user with a {idClaimType} claim gets a session");
        (await PostAsync(app, Initialized, aliceSession, asUser: null)).Dispose();

        using var bobLists = await PostAsync(app, ToolsList, aliceSession, asUser: "bob");
        using var bobEnds = await DeleteAsync(app, aliceSession, asUser: "bob");
        using var anonymousLists = await PostAsync(app, ToolsList, aliceSession, asUser: "-");
        using var aliceLists = await PostAsync(app, ToolsList, aliceSession, asUser: null);

        using (new AssertionScope())
        {
            bobLists.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            bobEnds.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            anonymousLists.StatusCode.Should().Be(HttpStatusCode.Forbidden, "an anonymous caller cannot use a signed-in user's session");
            aliceLists.StatusCode.Should().Be(HttpStatusCode.OK, "the session survives the strangers");
            (await aliceLists.Content.ReadAsStringAsync()).Should().Contain("export_ledger", "Alice keeps her own roles");
        }
    }

    [Fact]
    public async Task The_README_claims_transformation_gives_a_Windows_user_a_session_of_their_own()
    {
        // Windows authentication's shape, with the Server README's recipe registered as the README writes it.
        await using var app = await CreateAsync(ClaimTypes.Name,
            s => s.AddTransient<IClaimsTransformation, McpUserIdClaimsTransformation>());

        using var aliceOpens = await PostAsync(app, Initialize, sessionId: null, asUser: null);
        var aliceSession = SessionIdOf(aliceOpens);
        aliceSession.Should().NotBeNullOrEmpty("the transformation gives Alice a NameIdentifier, so she gets a session");
        (await PostAsync(app, Initialized, aliceSession, asUser: null)).Dispose();

        using var bobLists = await PostAsync(app, ToolsList, aliceSession, asUser: "bob");
        using var aliceLists = await PostAsync(app, ToolsList, aliceSession, asUser: null);

        using (new AssertionScope())
        {
            bobLists.StatusCode.Should().Be(HttpStatusCode.Forbidden, "Bob's name becomes his own NameIdentifier, not Alice's");
            aliceLists.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    /// <summary>The Server README's recipe, copied unchanged: the README's claims ledger points at this class.</summary>
    public sealed class McpUserIdClaimsTransformation : IClaimsTransformation
    {
        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            // Windows authentication: the account name (DOMAIN\user) is stable and unique.
            if (principal.Identity is ClaimsIdentity { IsAuthenticated: true } identity
                && identity.FindFirst(ClaimTypes.NameIdentifier) is null
                && identity.FindFirst(ClaimTypes.Name) is { } name)
            {
                identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, name.Value, name.ValueType, name.Issuer));
            }
            return Task.FromResult(principal);
        }
    }

    /// <summary>A JSON-RPC message as Alice (<paramref name="asUser"/> null) or as another caller.</summary>
    private static async Task<HttpResponseMessage> PostAsync(ServerAppFactory app, string body, string? sessionId, string? asUser)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        Address(request, sessionId, asUser);
        return await app.Client.SendAsync(request);
    }

    /// <summary>The DELETE that ends a session.</summary>
    private static async Task<HttpResponseMessage> DeleteAsync(ServerAppFactory app, string? sessionId, string? asUser)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        Address(request, sessionId, asUser);
        return await app.Client.SendAsync(request);
    }

    private static void Address(HttpRequestMessage request, string? sessionId, string? asUser)
    {
        if (sessionId is not null) request.Headers.Add("Mcp-Session-Id", sessionId);
        if (asUser is not null) request.Headers.Add(ServerAppFactory.AsUserHeader, asUser);
    }

    private static string? SessionIdOf(HttpResponseMessage response)
        => response.Headers.TryGetValues("Mcp-Session-Id", out var ids) ? ids.First() : null;
}
