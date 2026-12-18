using System.Collections.Immutable;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace Novior.MentorAgent.Analyzers;

/// <summary>The types of Novior.MentorAgent the analyzers look for, by their metadata names, and what they share.</summary>
internal static class MentorSymbols
{
    internal const string MentorAction = "Novior.MentorAgent.Attributes.MentorActionAttribute";
    internal const string Team = "Novior.MentorAgent.Attributes.MentorTeamAttribute";
    internal const string Agent = "Novior.MentorAgent.Attributes.MentorAgentAttribute";
    internal const string Skill = "Novior.MentorAgent.Attributes.MentorSkillAttribute";
    internal const string ActionRegistrations = "Novior.MentorAgent.Options.MentorActionRegistrations";

    /// <summary>
    /// <c>TeamMemberAttribute</c> is declared outside any namespace, so it is looked up in the assembly of
    /// <c>[MentorTeam]</c>, never by its name alone: a class of the same name elsewhere is not this one.
    /// </summary>
    internal const string TeamMember = "TeamMemberAttribute";

    /// <summary>
    /// The application of <paramref name="attribute"/> among <paramref name="attributes"/>, or null. The attributes of
    /// MentorAgent are sealed, so the class is compared as it is.
    /// </summary>
    internal static AttributeData? Find(ImmutableArray<AttributeData> attributes, INamedTypeSymbol attribute)
    {
        foreach (var data in attributes)
        {
            if (SymbolEqualityComparer.Default.Equals(data.AttributeClass, attribute))
                return data;
        }
        return null;
    }

    /// <summary>Where a warning about an attribute goes: on the attribute as written, else on the symbol's name.</summary>
    internal static Location LocationOf(AttributeData attribute, ISymbol symbol, CancellationToken cancellationToken)
    {
        var syntax = attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken);
        if (syntax is not null)
            return syntax.GetLocation();
        return symbol.Locations.Length > 0 ? symbol.Locations[0] : Location.None;
    }
}
