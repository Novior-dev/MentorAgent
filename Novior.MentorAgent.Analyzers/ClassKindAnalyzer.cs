using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Novior.MentorAgent.Analyzers;

/// <summary>
/// Story 1557 — the kind of a class, checked where its attributes are written. MENTORAR004 is
/// <c>kind.team-needs-members</c>: a <c>[MentorTeam]</c> class with no public <c>[TeamMember]</c> property is left out
/// when the application starts. MENTORAR005 is <c>kind.one-per-class</c>: a class marked as more than one of team, agent
/// and skill is read as the first of them, and nothing says so when the application starts. Only the classes the scan
/// reads are looked at: classes that are not abstract (<c>scan.concrete-classes</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ClassKindAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(MentorDiagnostics.TeamWithoutMembers, MentorDiagnostics.MoreThanOneKind);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var compilation = start.Compilation;
            if (compilation.GetTypeByMetadataName(MentorSymbols.Team) is not { } team
                || compilation.GetTypeByMetadataName(MentorSymbols.Agent) is not { } agent
                || compilation.GetTypeByMetadataName(MentorSymbols.Skill) is not { } skill)
                return;
            var kinds = new Kinds(team, agent, skill, team.ContainingAssembly.GetTypeByMetadataName(MentorSymbols.TeamMember));
            start.RegisterSymbolAction(symbol => AnalyzeType(symbol, kinds), SymbolKind.NamedType);
        });
    }

    private static void AnalyzeType(SymbolAnalysisContext context, Kinds kinds)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        // A static class is abstract to reflection: the scan does not read it either.
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic)
            return;

        var attributes = type.GetAttributes();
        var team = MentorSymbols.Find(attributes, kinds.Team);
        var marked = new List<string>(3);
        if (team is not null)
            marked.Add("[MentorTeam]");
        var agent = MentorSymbols.Find(attributes, kinds.Agent);
        if (agent is not null)
            marked.Add("[MentorAgent]");
        if (MentorSymbols.Find(attributes, kinds.Skill) is not null)
            marked.Add("[MentorSkill]");

        if (marked.Count > 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                MentorDiagnostics.MoreThanOneKind, type.Locations.Length > 0 ? type.Locations[0] : Location.None,
                type.Name, Join(marked), team is not null ? "a team" : "an agent"));
        }

        if (team is not null && !HasMember(type, kinds.TeamMember))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                MentorDiagnostics.TeamWithoutMembers, MentorSymbols.LocationOf(team, type, context.CancellationToken), type.Name));
        }
    }

    /// <summary>
    /// Whether the team has a public property with <c>[TeamMember]</c>, declared on the class or inherited, as
    /// <c>GetProperties()</c> finds them. When the attribute cannot be found, the answer is yes: no warning without a reason.
    /// </summary>
    private static bool HasMember(INamedTypeSymbol type, INamedTypeSymbol? teamMember)
    {
        if (teamMember is null)
            return true;
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is IPropertySymbol { DeclaredAccessibility: Accessibility.Public } property
                    && MentorSymbols.Find(property.GetAttributes(), teamMember) is not null)
                    return true;
            }
        }
        return false;
    }

    private static string Join(List<string> marked) => marked.Count == 2
        ? $"{marked[0]} and {marked[1]}"
        : $"{marked[0]}, {marked[1]} and {marked[2]}";

    /// <summary>The attributes of the kinds, from the compilation of the application.</summary>
    private sealed class Kinds
    {
        public Kinds(INamedTypeSymbol team, INamedTypeSymbol agent, INamedTypeSymbol skill, INamedTypeSymbol? teamMember)
        {
            Team = team;
            Agent = agent;
            Skill = skill;
            TeamMember = teamMember;
        }

        public INamedTypeSymbol Team { get; }

        public INamedTypeSymbol Agent { get; }

        public INamedTypeSymbol Skill { get; }

        public INamedTypeSymbol? TeamMember { get; }
    }
}
