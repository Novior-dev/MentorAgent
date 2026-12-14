using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;

namespace Novior.MentorAgent.Core;

/// <summary>
/// Story 2036 — the pages read from the routes that <c>navigate_to</c>, the pages of the instructions and the sections of
/// the application offer besides those with <c>[MentorPage]</c>, with <see cref="MentorAutoMentorOptions.NavigateToRoutes"/>
/// on (<c>page.navigate-routes</c>). Worked out once for a session, for its user. A page enters when it is the host's (the
/// server has the type of no other), its route has no parameter, it is under no prefix of
/// <see cref="MentorAutoMentorOptions.NavigationExclude"/>, no <c>[MentorPage]</c> has its route, and the user may open it:
/// <c>[Authorize]</c> and <c>[AllowAnonymous]</c> on the component, as the router reads them, or the application's fallback
/// policy for a page with neither. A policy that cannot be evaluated leaves the page out. Within
/// <see cref="MentorAutoMentorOptions.NavigationLimit"/>, in the order of the routes.
/// </summary>
internal static class MentorRoutePages
{
    /// <summary>The longest name of a page the model reads.</summary>
    internal const int MaxName = 60;

    internal static async Task<IReadOnlyList<PageDiscoveryInfo>> PagesToOfferAsync(
        IReadOnlyList<PageDiscoveryInfo> declared, MentorPageDirectory directory, MentorAutoMentorOptions auto,
        ClaimsPrincipal? user, IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        var limit = auto.NavigationLimit;
        if (!auto.Enabled || !auto.NavigateToRoutes || limit <= 0) return [];

        var exclude = (auto.NavigationExclude ?? MentorAutoMentorOptions.DefaultNavigationExclude)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => "/" + p.Trim().Trim('/'))
            .ToList();
        user ??= new ClaimsPrincipal(new ClaimsIdentity());

        var candidates = directory.Pages()
            .Where(p => p.Origin == MentorPageDirectory.PageOrigin.Host && p.ComponentType is not null)
            .Where(p => !p.Route.Contains('{'))
            .Where(p => !exclude.Any(prefix => Under(p.Route, prefix)))
            .Where(p => !declared.Any(d => MentorOrchestrator.SamePagePath(d.Url, p.Route)))
            .OrderBy(p => p.Route, StringComparer.Ordinal);

        var pages = new List<PageDiscoveryInfo>();
        foreach (var page in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var may = await MayOpenAsync(page.ComponentType!, user, services);
            if (may is null && directory.FirstTime("page.navigate-policy"))
                logger.LogDebug(
                    "[MentorAgent] page.navigate-policy: the authorization of a page read from the routes could not be evaluated; the page is not offered. This is written once.");
            if (may != true) continue;

            if (pages.Count == limit)
            {
                if (directory.FirstTime("page.navigate-limit"))
                    logger.LogDebug(
                        "[MentorAgent] page.navigate-limit: more pages read from the routes than AutoMentor.NavigationLimit ({Limit}); the first {Limit} in the order of their routes are offered. This is written once.",
                        limit, limit);
                break;
            }
            pages.Add(new PageDiscoveryInfo(page.Route, NameOf(page.ComponentType!), null, HasUIActions: false,
                ReadyTimeout: DefaultReadyTimeout, FromRoute: true));
        }
        return pages;
    }

    /// <summary>How long <c>navigate_to</c> waits for a page read from the routes that has recipes: as for <c>[MentorPage]</c>.</summary>
    internal static readonly int DefaultReadyTimeout = new MentorPageAttribute { Url = "/", Name = "Page" }.ReadyTimeout;

    /// <summary>Whether <paramref name="route"/> is <paramref name="prefix"/> or under it, segment by segment.</summary>
    internal static bool Under(string route, string prefix)
    {
        if (prefix == "/") return true;
        var path = route.TrimEnd('/');
        return path.Equals(prefix, StringComparison.OrdinalIgnoreCase)
               || path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the user may open the page, as the router decides it: true, false, or null when the authorization cannot
    /// be evaluated (a policy that is not registered, a handler that throws, no authorization services).
    /// </summary>
    internal static async Task<bool?> MayOpenAsync(Type component, ClaimsPrincipal user, IServiceProvider services)
    {
        try
        {
            var attributes = component.GetCustomAttributes(inherit: true);
            if (attributes.OfType<IAllowAnonymous>().Any()) return true;

            var provider = services.GetService<IAuthorizationPolicyProvider>();
            var authorize = attributes.OfType<IAuthorizeData>().ToArray();
            AuthorizationPolicy? policy;
            if (authorize.Length > 0)
            {
                if (provider is null) return null;
                policy = await AuthorizationPolicy.CombineAsync(provider, authorize);
            }
            else
            {
                // A page with neither: the endpoint of a Blazor Web App applies the fallback policy, if any.
                if (provider is null) return true;
                policy = await provider.GetFallbackPolicyAsync();
            }
            if (policy is null) return true;

            if (services.GetService<IAuthorizationService>() is not { } authorization) return null;
            return (await authorization.AuthorizeAsync(user, resource: null, policy)).Succeeded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The name of a page read from the routes, as the model reads it: its component's name in words ("OrderList" →
    /// "Order list"), letters and digits only, at most <see cref="MaxName"/> characters.
    /// </summary>
    internal static string NameOf(Type component)
    {
        var name = component.Name;
        var tick = name.IndexOf('`');
        if (tick > 0) name = name[..tick];

        var words = new List<string>();
        var word = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsLetterOrDigit(c))
            {
                Flush();
                continue;
            }
            var startsWord = word.Length > 0 && char.IsUpper(c)
                && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])
                    || (i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1])));
            if (startsWord) Flush();
            word.Append(c);
        }
        Flush();

        if (words.Count == 0) return "Page";
        var text = string.Join(" ", words.Select((w, i) =>
            i == 0 ? char.ToUpperInvariant(w[0]) + w[1..]
            : w.All(char.IsUpper) && w.Length > 1 ? w
            : w.ToLowerInvariant()));
        return text.Length <= MaxName ? text : text[..MaxName].TrimEnd();

        void Flush()
        {
            if (word.Length > 0) words.Add(word.ToString());
            word.Clear();
        }
    }
}
