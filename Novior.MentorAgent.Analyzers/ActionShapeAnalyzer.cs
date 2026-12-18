using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Novior.MentorAgent.Analyzers;

/// <summary>
/// Story 1557 — the rules of ACTION-RULES.md on which methods become actions, checked where the attribute is written: a
/// <c>[MentorAction]</c> the scan will never read is reported when the application compiles, not found out when the model
/// does not see the action. MENTORAR001 is <c>scan.public-instance-declared</c>, MENTORAR002 <c>scan.concrete-classes</c>.
/// Only <c>[MentorAction]</c> is looked at: <c>[Description]</c> alone is common outside MentorAgent (Microsoft.Extensions.AI
/// reads it on the functions it builds), so a warning on it would fall on code that is not an action at all.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ActionShapeAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(MentorDiagnostics.NotPublicInstance, MentorDiagnostics.NotConcreteClass);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            // A project that does not reference MentorAgent has nothing to check, and an attribute of the same name in another
            // namespace is not this one.
            if (start.Compilation.GetTypeByMetadataName(MentorSymbols.MentorAction) is not { } mentorAction)
                return;
            start.RegisterSymbolAction(symbol => AnalyzeMethod(symbol, mentorAction), SymbolKind.Method);
        });
    }

    private static void AnalyzeMethod(SymbolAnalysisContext context, INamedTypeSymbol mentorAction)
    {
        var method = (IMethodSymbol)context.Symbol;
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation))
            return;

        var attribute = MentorSymbols.Find(method.GetAttributes(), mentorAction);
        if (attribute is null)
            return;

        if (method.ContainingType is not { } type)
            return;
        var (rule, reason) = Reason(method, type);
        if (rule is null)
            return;

        context.ReportDiagnostic(Diagnostic.Create(
            rule, MentorSymbols.LocationOf(attribute, method, context.CancellationToken), $"{type.Name}.{method.Name}", reason));
    }

    /// <summary>
    /// The rule a <c>[MentorAction]</c> method breaks, and why, or no rule. The kind of the type comes first: a method of an
    /// interface is public, and is still not read.
    /// </summary>
    private static (DiagnosticDescriptor? Rule, string Reason) Reason(IMethodSymbol method, INamedTypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Interface)
            return (MentorDiagnostics.NotConcreteClass, $"{type.Name} is an interface");
        if (type.TypeKind == TypeKind.Struct)
            return (MentorDiagnostics.NotConcreteClass, $"{type.Name} is a struct");
        if (method.IsStatic)
            return (MentorDiagnostics.NotPublicInstance, "the method is static");
        if (method.MethodKind == MethodKind.ExplicitInterfaceImplementation)
            return (MentorDiagnostics.NotPublicInstance, "an explicit interface implementation is not public");
        if (method.DeclaredAccessibility != Accessibility.Public)
            return (MentorDiagnostics.NotPublicInstance, $"the method is {Describe(method.DeclaredAccessibility)}");
        // An abstract or virtual method passes to the override of a class the scan reads (scan.override-keeps-action).
        if (type.IsAbstract && !(method.IsAbstract || method.IsVirtual || (method.IsOverride && !method.IsSealed)))
            return (MentorDiagnostics.NotConcreteClass,
                $"{type.Name} is abstract and no override can carry the method, so no class the scan reads declares it");
        return (null, "");
    }

    private static string Describe(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Private => "private",
        Accessibility.Internal => "internal",
        Accessibility.Protected => "protected",
        Accessibility.ProtectedOrInternal => "protected internal",
        Accessibility.ProtectedAndInternal => "private protected",
        _ => "not public",
    };
}
