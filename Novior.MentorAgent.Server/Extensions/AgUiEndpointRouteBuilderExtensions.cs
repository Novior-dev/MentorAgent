using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Novior.MentorAgent.Options;
using Novior.MentorAgent.Server.Endpoints;

namespace Novior.MentorAgent.Extensions;

/// <summary>Story 1326 — maps the AG-UI endpoint of Novior.MentorAgent.Server.</summary>
public static class AgUiEndpointRouteBuilderExtensions
{
    private static readonly ConditionalWeakTable<IServiceProvider, object> _openWarned = new();

    /// <summary>
    /// Maps the AG-UI endpoint: <c>POST</c> with a <c>RunAgentInput</c>, answered with the run's events, for chat
    /// components that speak the AG-UI protocol (1.0). Off until called: <c>MapMentorAgentServer()</c> does not map it.
    /// A turn here passes the gate, the policies and the per-user limits as on the other channels, with
    /// <c>MentorActionSurface.AgUi</c>.
    ///
    /// <code>
    /// builder.Services.AddMentorAgentServer();
    /// app.MapMentorAgentAgUi().RequireAuthorization();
    /// </code>
    ///
    /// <para>
    /// The endpoint follows the application's authorization: put <c>RequireAuthorization()</c> on what this returns, as
    /// on <c>/mentor/chat</c>. Only a signed-in caller keeps a thread — the conversation of a <c>threadId</c> — from one
    /// turn to the next; an anonymous caller's conversation ends with its turn. With no authorization on the endpoint the
    /// application logs a warning at start.
    /// </para>
    /// </summary>
    /// <param name="endpoints">The application's endpoint route builder.</param>
    /// <param name="pattern">The endpoint's path. Default: <c>/mentor/ag-ui</c>.</param>
    /// <param name="configure">The limits of the threads, and the front end's actions (<see cref="MentorAgUiOptions"/>).</param>
    /// <returns>The endpoint's builder, for the application's authorization and CORS.</returns>
    public static IEndpointConventionBuilder MapMentorAgentAgUi(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/mentor/ag-ui",
        Action<MentorAgUiOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (endpoints.ServiceProvider.GetService<MentorAgUiThreads>() is null)
            throw new InvalidOperationException(
                "MapMentorAgentAgUi needs the server's services: call builder.Services.AddMentorAgentServer() first.");

        var options = new MentorAgUiOptions();
        configure?.Invoke(options);
        if (options.ThreadIdleTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(configure), options.ThreadIdleTimeout, "ThreadIdleTimeout cannot be negative.");
        if (options.MaxThreadsPerCaller < 1)
            throw new ArgumentOutOfRangeException(nameof(configure), options.MaxThreadsPerCaller, "MaxThreadsPerCaller must be at least 1.");
        if (options.ResumeWindow <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(configure), options.ResumeWindow, "ResumeWindow must be greater than zero.");
        if (!Novior.MentorAgent.Core.MentorPageActionTrace.IsPageName(options.PageName))
            throw new ArgumentException(
                "PageName must be 1 to 128 characters, not white space only, with no control or format character.", nameof(configure));

        if (options.FrontEndContext) WarnIfContextLeftOut(endpoints.ServiceProvider, pattern);

        var builder = endpoints.MapPost(pattern, MentorAgUiEndpoint.HandleAsync)
            .WithMetadata(options)
            .WithDisplayName($"AG-UI {pattern}");

        // Finally: after the application's own conventions, so a RequireAuthorization() put on what this returns is seen.
        builder.Finally(b => WarnIfOpen(endpoints.ServiceProvider, b, pattern));
        return builder;
    }

    /// <summary>
    /// Story 1790 — where the coordinator cannot carry the front end's context for one run only, it is left out, and the
    /// log says why.
    /// </summary>
    private static void WarnIfContextLeftOut(IServiceProvider services, string pattern)
    {
        var why = services.GetService<IOptions<MentorOptions>>()?.Value switch
        {
            { UseServiceManagedHistory: true } => "UseServiceManagedHistory is on, and the service would keep it in the stored conversation",
            { Agent: not null }                => "the coordinator is a pre-built Agent (Path B)",
            _                                  => null,
        };
        if (why is null) return;

        services.GetService<ILoggerFactory>()?.CreateLogger("Novior.MentorAgent.Server").LogWarning(
            "[MentorAgent] {Pattern} (AG-UI): FrontEndContext is on, but {Why}: the data a front end declares (ag-ui.context) " +
            "does not reach the model.", pattern, why);
    }

    private static void WarnIfOpen(IServiceProvider services, EndpointBuilder builder, string pattern)
    {
        if (builder.Metadata.OfType<IAuthorizeData>().Any()) return;
        if (!_openWarned.TryAdd(services, new object())) return;

        services.GetService<ILoggerFactory>()?.CreateLogger("Novior.MentorAgent.Server").LogWarning(
            "[MentorAgent] {Pattern} (AG-UI) runs a paid turn for anyone who can reach it, and an anonymous caller's " +
            "conversation ends with its turn: only a signed-in caller keeps a thread. Require authentication — " +
            "app.MapMentorAgentAgUi().RequireAuthorization() — if the endpoint is public.", pattern);
    }
}
