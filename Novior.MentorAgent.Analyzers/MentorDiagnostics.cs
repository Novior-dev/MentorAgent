using Microsoft.CodeAnalysis;

namespace Novior.MentorAgent.Analyzers;

/// <summary>
/// Story 1557 — the warnings of the analyzers, one per rule of ACTION-RULES.md checked when the application compiles.
/// Every message names its rule. A warning, never an error: an application that updates the package keeps building, and
/// each code is switched off on its own (<c>dotnet_diagnostic.MENTORAR001.severity = none</c> in .editorconfig, or
/// <c>NoWarn</c>).
/// </summary>
public static class MentorDiagnostics
{
    /// <summary>The category of every warning of the analyzers.</summary>
    public const string Category = "Novior.MentorAgent.Actions";

    /// <summary>The rules the warnings name, in the repository published on GitHub.</summary>
    public const string HelpLink = "https://github.com/Novior-dev/MentorAgent/blob/main/ACTION-RULES.md";

    /// <summary>MENTORAR001, rule <c>scan.public-instance-declared</c>: a <c>[MentorAction]</c> on a method that is static or not public.</summary>
    public static readonly DiagnosticDescriptor NotPublicInstance = new(
        id: "MENTORAR001",
        title: "[MentorAction] on a method that is not a public instance method",
        messageFormat: "[MentorAction] on {0} has no effect: {1}. Only public instance methods declared on the class become actions (rule scan.public-instance-declared).",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "MentorAgent reads the public instance methods a class declares. A static, internal, protected or private " +
                     "method, or an explicit interface implementation, never becomes an action, whatever its attribute says.",
        helpLinkUri: HelpLink);

    /// <summary>MENTORAR002, rule <c>scan.concrete-classes</c>: a <c>[MentorAction]</c> no class the scan reads carries.</summary>
    public static readonly DiagnosticDescriptor NotConcreteClass = new(
        id: "MENTORAR002",
        title: "[MentorAction] on a method no concrete class carries",
        messageFormat: "[MentorAction] on {0} has no effect: {1}. Only classes that are not abstract are read (rule scan.concrete-classes).",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "MentorAgent reads classes that are not abstract. A method of an interface or a struct never becomes an " +
                     "action, and neither does a method of an abstract class that no override can carry (rule " +
                     "scan.override-keeps-action): one that is not abstract, not virtual, or a sealed override.",
        helpLinkUri: HelpLink);

    /// <summary>MENTORAR003, rule <c>fluent.method-must-exist</c>: a registration of <c>MentorOptions.Actions</c> that stops the application when it starts.</summary>
    public static readonly DiagnosticDescriptor RegistrationFails = new(
        id: "MENTORAR003",
        title: "An action registration that stops the application when it starts",
        messageFormat: "This registration stops the application when it starts: {0}. Actions.Add names one public instance method declared on a concrete class, not generic, and the only public method with that name (rule fluent.method-must-exist).",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "MentorOptions.Actions.Add checks the class and the method when the application starts, and throws an " +
                     "ArgumentException that stops it. Where the method is named by a constant, nameof included, and the class " +
                     "by the type argument or by typeof, the analyzer runs the same checks, in the same order and with the " +
                     "same words as the exception.",
        helpLinkUri: HelpLink);

    /// <summary>MENTORAR004, rule <c>kind.team-needs-members</c>: a <c>[MentorTeam]</c> with no <c>[TeamMember]</c> property.</summary>
    public static readonly DiagnosticDescriptor TeamWithoutMembers = new(
        id: "MENTORAR004",
        title: "[MentorTeam] on a class with no [TeamMember] property",
        messageFormat: "[MentorTeam] on {0} has no effect: the class has no public property with [TeamMember]. The team is left out when the application starts (rule kind.team-needs-members).",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A team is built from the public properties of its class that carry [TeamMember]. A [MentorTeam] class " +
                     "without one is left out when the application starts, with a warning in the log.",
        helpLinkUri: HelpLink);

    /// <summary>MENTORAR005, rule <c>kind.one-per-class</c>: a class marked as more than one of team, agent and skill.</summary>
    public static readonly DiagnosticDescriptor MoreThanOneKind = new(
        id: "MENTORAR005",
        title: "A class marked as more than one kind",
        messageFormat: "{0} is marked {1}: a class is of one kind only. In the order [MentorTeam], [MentorAgent], [MentorSkill], it is {2} (rule kind.one-per-class).",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "MentorAgent reads one kind per class: a team before an agent, an agent before a skill. The attributes " +
                     "after the first do not decide what the class is, and nothing says so when the application starts. " +
                     "[MentorPage] is separate and does not count.",
        helpLinkUri: HelpLink);
}
