using System.Net.Http;
using Novior.MentorAgent.Models;

namespace Novior.MentorAgent.Core;

/// <summary>
/// BUG-313 — where the headers configured for a remote A2A agent may go. They are the application's credentials for
/// the agent at <see cref="MentorRemoteAgent.AgentCardUrl"/>: an address the agent's card announces is used only on
/// that address's scheme, host and port, or on a host the application listed in <see cref="MentorRemoteAgent.AllowedHosts"/>,
/// and plain http only where the application chose it or on loopback. A redirect is not the application's choice of
/// destination, so the client follows none.
/// </summary>
internal static class A2ARemoteEndpointPolicy
{
    /// <summary>
    /// Why <paramref name="announced"/> may not receive the agent's requests, or <c>null</c> when it may.
    /// </summary>
    internal static string? Refusal(Uri cardUrl, Uri announced, IReadOnlyCollection<string>? allowedHosts)
    {
        if (SameOrigin(cardUrl, announced))
            return null;   // where the application pointed: its scheme, its host, its port

        var https = string.Equals(announced.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var http  = string.Equals(announced.Scheme, Uri.UriSchemeHttp,  StringComparison.OrdinalIgnoreCase);

        if (!https && !http)
            return "a scheme other than http or https";

        // Before the host: a card served over https that announces http on its own host is a downgrade, not a new host.
        if (http && !announced.IsLoopback)
            return "plain http to a host that is not loopback";

        if (!Listed(announced, allowedHosts))
            return "not the scheme, host and port of AgentCardUrl, nor a host in AllowedHosts";

        return null;
    }

    /// <summary>
    /// The client for one remote agent: no automatic redirect (custom headers such as <c>X-Api-Key</c> survive one to
    /// another host; only <c>Authorization</c> is dropped) and no cookies a remote could set for the next request.
    /// </summary>
    internal static HttpClient CreateHttpClient()
        => new(new RedirectRefusingHandler(
            "if the new address is the agent's, set AgentCardUrl to it (the base address, without " +
            "/.well-known/agent-card.json)."));

    private static bool SameOrigin(Uri a, Uri b)
        => string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
           && a.Port == b.Port;

    private static bool Listed(Uri announced, IReadOnlyCollection<string>? allowedHosts)
    {
        if (allowedHosts is not { Count: > 0 })
            return false;

        var hostAndPort = $"{announced.IdnHost}:{announced.Port}";
        foreach (var entry in allowedHosts)
        {
            var e = entry?.Trim();
            if (string.IsNullOrEmpty(e))
                continue;
            if (string.Equals(e, announced.IdnHost, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e, announced.Host, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e, hostAndPort, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Turns a redirect into an error that names where it pointed: whoever has a legitimate one learns which address
    /// to configure, and the headers never follow it. Its own inner handler follows no redirect and keeps no cookies.
    /// Internal and not tied to A2A, so another client that carries credentials (the MCP client) can use it too;
    /// <paramref name="advice"/> ends the error with what that client's user should configure.
    /// </summary>
    internal sealed class RedirectRefusingHandler(string advice) : DelegatingHandler(
        new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is < 300 or > 399 || status == 304)
                return response;

            var from = request.RequestUri?.GetLeftPart(UriPartial.Path);
            var location = response.Headers.Location;
            var to = location is null ? null
                : (location.IsAbsoluteUri ? location : new Uri(request.RequestUri!, location)).GetLeftPart(UriPartial.Path);
            response.Dispose();

            throw new HttpRequestException(
                $"{from} answered {status} with a redirect to {to ?? "no address"}. Redirects are not followed, so " +
                $"the configured headers reach only the configured address: {advice}");
        }
    }
}
