using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Novior.MentorAgent.Analyzers;

/// <summary>
/// Story 1557 — MENTORAR003, rule <c>fluent.method-must-exist</c>: <c>MentorOptions.Actions.Add</c> checks its class and its
/// method when the application starts, and throws when they cannot be an action. Where the method is named by a constant,
/// <c>nameof</c> included, and the class by the type argument or by <c>typeof</c>, the same checks run when the application
/// compiles, in the same order and with the same words as the exception. A name or a type known only when the application
/// runs is left to the check at startup.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ActionRegistrationAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(MentorDiagnostics.RegistrationFails);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.GetTypeByMetadataName(MentorSymbols.ActionRegistrations) is not { } registrations)
                return;
            start.RegisterOperationAction(operation => AnalyzeInvocation(operation, registrations), OperationKind.Invocation);
        });
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, INamedTypeSymbol registrations)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var target = invocation.TargetMethod;
        if (target.Name != "Add" || !SymbolEqualityComparer.Default.Equals(target.ContainingType, registrations))
            return;

        // The method parameter is named "method" in both forms, Add<T>(method, configure) and Add(type, method, configure).
        if (Argument(invocation, "method") is not { } method)
            return;
        var constant = method.Value.ConstantValue;
        if (!constant.HasValue || constant.Value is not string name || string.IsNullOrWhiteSpace(name))
            return;
        if (ClassOf(invocation, target) is not { } type)
            return;
        if (Reason(type, name) is not { } reason)
            return;

        context.ReportDiagnostic(Diagnostic.Create(MentorDiagnostics.RegistrationFails, method.Syntax.GetLocation(), reason));
    }

    private static IArgumentOperation? Argument(IInvocationOperation invocation, string parameter)
    {
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter?.Name == parameter)
                return argument;
        }
        return null;
    }

    /// <summary>
    /// The class the registration names, when the code says which: the type argument of <c>Add&lt;T&gt;</c>, or the operand
    /// of <c>typeof</c>. A type parameter, or a <see cref="System.Type"/> held in a variable, is known only when the
    /// application runs.
    /// </summary>
    private static INamedTypeSymbol? ClassOf(IInvocationOperation invocation, IMethodSymbol target)
    {
        var type = target.IsGenericMethod
            ? target.TypeArguments.Length == 1 ? target.TypeArguments[0] as INamedTypeSymbol : null
            : Argument(invocation, "type")?.Value is ITypeOfOperation { TypeOperand: INamedTypeSymbol operand } ? operand : null;
        // A delegate is a class to reflection, but its methods are not ordinary ones: left to the check at startup.
        return type is null || type.TypeKind is TypeKind.Error or TypeKind.Delegate ? null : type;
    }

    /// <summary>
    /// Why <c>Add</c> throws for <paramref name="name"/> of <paramref name="type"/>, as the first sentence of its exception,
    /// or null when it accepts them. The order is the exception's: the class, then how many public methods have the name,
    /// then static, then generic. <see cref="ISymbol.MetadataName"/> is what <c>Type.Name</c> says.
    /// </summary>
    private static string? Reason(INamedTypeSymbol type, string name)
    {
        // Reflection: a struct, an interface or an enum is not a class, a static class is abstract, and an unbound generic
        // type contains generic parameters.
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic || type.IsUnboundGenericType)
            return $"{type.MetadataName} is not a concrete class";

        // GetMethods(Public | Instance | Static | DeclaredOnly) without the special names: accessors, operators and
        // constructors are not ordinary methods.
        var named = type.GetMembers(name).OfType<IMethodSymbol>()
            .Where(m => m.MethodKind == MethodKind.Ordinary && m.DeclaredAccessibility == Accessibility.Public)
            .ToList();
        if (named.Count == 0)
            return $"{type.MetadataName} declares no public method {name}";
        if (named.Count > 1)
            return $"{type.MetadataName} declares {named.Count} public methods named {name}";
        if (named[0].IsStatic)
            return $"{type.MetadataName}.{name} is static";
        if (named[0].IsGenericMethod)
            return $"{type.MetadataName}.{name} is generic";
        return null;
    }
}
