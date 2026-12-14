namespace Novior.MentorAgent.Options;

/// <summary>
/// The AutoMentor's side in the application (<see cref="MentorOptions.AutoMentor"/>): whether MentorAgent looks for
/// methods that could become actions, its candidates, and the perimeter it looks in. The perimeter is the code's
/// only: nothing outside it becomes an action, whatever a service or a document says. A candidate is an action of the
/// coordinator that starts off and asks for a confirmation; an <c>IMentorActionGovernor</c> may turn it on. Read once,
/// at startup. The rules are the <c>candidate</c> area of ACTION-RULES.md.
/// <code>
/// options.AutoMentor.Enabled = true;
/// options.AutoMentor.Namespaces = ["Shop.Services"];
/// </code>
/// </summary>
public sealed class MentorAutoMentorOptions
{
    /// <summary>
    /// Whether MentorAgent looks for candidates. Off by default: without it nothing is a candidate
    /// (<c>candidate.opt-in</c>).
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The assemblies the candidates are taken from. Empty, the default, takes <see cref="MentorOptions.ScanAssemblies"/>.
    /// </summary>
    public Assembly[] Scan { get; set; } = [];

    /// <summary>
    /// The perimeter: the namespaces a candidate's class must be in, each with the namespaces under it
    /// (<c>Shop.Services</c> covers <c>Shop.Services.Orders</c>, not <c>Shop.ServicesLegacy</c>). Empty, the default,
    /// gives no candidate, and a warning in the log says so when <see cref="Enabled"/> is on.
    /// </summary>
    public string[] Namespaces { get; set; } = [];

    /// <summary>
    /// The assemblies the pages are read from besides the usual ones. With <see cref="Enabled"/> on, MentorAgent reads
    /// the pages of the application once, from the components that carry <c>@page</c>: those of the entry assembly and
    /// of the assemblies it references that use the components, such as the client project of an Auto application or a
    /// Razor class library given to <c>AddAdditionalAssemblies</c>. Add here an assembly with pages the entry assembly
    /// does not reference. Empty by default.
    /// </summary>
    public Assembly[] PageAssemblies { get; set; } = [];

    /// <summary>
    /// Whether the widget observes the pages the users open, with <see cref="Enabled"/> on: on by default. It sends the
    /// structure of what each page shows, dialogs, tabs and panels included, never a value, never the text of a
    /// structure that repeats, and an element reaches the pages only once more than one user saw it the same. The
    /// observed elements are kept in memory. Off: nothing is observed (<c>page.observe-off</c>).
    /// </summary>
    public bool ObservePages { get; set; } = true;

    /// <summary>
    /// Whether the model may also take the user to the pages read from the routes, with <see cref="Enabled"/> on: off by
    /// default, and then <c>navigate_to</c>, the pages the instructions list and the sections of the application are
    /// only those with <c>[MentorPage]</c>. On: the host's pages without a parameter in their route, that the user of the
    /// session may open, outside <see cref="NavigationExclude"/> and within <see cref="NavigationLimit"/>, each named after
    /// its component, for example "Order list (/orders)" (<c>page.navigate-routes</c>). A WebAssembly client's pages
    /// stay out: the server does not have their types. A page with <c>[MentorPage]</c> is always offered, with the name
    /// and the description of the attribute.
    /// <para>Read again for every new session: a change made while the application runs applies to the sessions that begin after it (<see cref="MentorRuntimeOptions"/>).</para>
    /// </summary>
    [MentorOptionReadAt(MentorOptionReadAt.Session)]
    [MentorOptionNarrowing(MentorOptionNarrowing.FalseIsNarrower)]
    public bool NavigateToRoutes { get; set; }

    /// <summary>
    /// The prefixes of the routes <see cref="NavigateToRoutes"/> never offers, each with the routes under it
    /// (<c>/Account</c> covers <c>/Account/Login</c>, not <c>/Accounts</c>). Null, the default, is <c>["/Account"]</c>:
    /// the pages of ASP.NET Core Identity. A list given replaces the default, so <c>[]</c> in code offers the Identity
    /// pages too; a configuration section can replace the list, not empty it. Read once, at startup.
    /// </summary>
    public string[]? NavigationExclude { get; set; }

    /// <summary>
    /// The most pages <see cref="NavigateToRoutes"/> adds to those with <c>[MentorPage]</c>: 40 by default. Past it, the
    /// first in the order of their routes, and a debug message says so once. Zero or less adds none. Read once, at
    /// startup.
    /// </summary>
    public int NavigationLimit { get; set; } = 40;

    /// <summary>What <see cref="NavigationExclude"/> null stands for: the pages of ASP.NET Core Identity.</summary>
    internal static readonly string[] DefaultNavigationExclude = ["/Account"];
}
