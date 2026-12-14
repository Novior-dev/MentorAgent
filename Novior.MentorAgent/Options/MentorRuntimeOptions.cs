using System.Collections.Frozen;
using System.Reflection;

namespace Novior.MentorAgent.Options;

/// <summary>
/// When MentorAgent reads an option of <see cref="MentorOptions"/>, and so from when a change made while the
/// application runs applies.
/// </summary>
public enum MentorOptionReadAt
{
    /// <summary>
    /// Before the application starts: at registration, or once by a service that keeps the value. Set it there: a change
    /// made while the application runs is not supported.
    /// </summary>
    Startup,

    /// <summary>Again for every new session: a change made while the application runs applies to the sessions that begin after it.</summary>
    Session,

    /// <summary>Again at every turn: a change made while the application runs applies from the next turn of every session.</summary>
    Turn,
}

/// <summary>
/// Which way the value of an option of <see cref="MentorOptions"/> narrows what MentorAgent does: the order in which
/// someone who may only tighten what the application's code set — a console, an administrator — compares two values.
/// <see cref="MentorRuntimeOptions.ChangeableOptions"/> gives it for every option that can be changed while the
/// application runs.
/// </summary>
public enum MentorOptionNarrowing
{
    /// <summary>
    /// No value is narrower than another: the option is not a limit. <see cref="MentorRuntimeOption.NoNarrowingReason"/>
    /// says why.
    /// </summary>
    None = 0,

    /// <summary>A <see cref="bool"/>: <see langword="true"/> is narrower, as for a check that is on.</summary>
    TrueIsNarrower = 1,

    /// <summary>A <see cref="bool"/>: <see langword="false"/> is narrower, as for a feature that is off.</summary>
    FalseIsNarrower = 2,

    /// <summary>A number: a lower value is narrower. The option says what a value below its least does.</summary>
    LowerIsNarrower = 3,

    /// <summary>A number: a higher value is narrower. The option says what zero or a negative value does.</summary>
    HigherIsNarrower = 4,

    /// <summary>
    /// A number or a duration: a lower value is narrower, but zero, or a negative value, is no limit at all, and so the
    /// widest. A <see cref="TimeSpan"/> is compared by its length.
    /// </summary>
    LowerIsNarrowerZeroIsUnlimited = 5,
}

/// <summary>
/// An option of <see cref="MentorOptions"/> that can be changed while the application runs, as
/// <see cref="MentorRuntimeOptions.ChangeableOptions"/> gives it.
/// </summary>
/// <param name="Name">The name of its <see cref="MentorOptions"/> property, as <c>nameof(MentorOptions.Language)</c> gives it.</param>
/// <param name="ReadAt">
/// When MentorAgent reads it: <see cref="MentorOptionReadAt.Session"/> or <see cref="MentorOptionReadAt.Turn"/>, as in
/// <see cref="MentorRuntimeOptions.Changeable"/>.
/// </param>
/// <param name="Narrowing">Which way its value narrows what MentorAgent does; <see cref="MentorOptionNarrowing.None"/> when it is not a limit.</param>
/// <param name="NoNarrowingReason">
/// With <see cref="MentorOptionNarrowing.None"/>, why no value is narrower than another, in English; otherwise
/// <see langword="null"/>.
/// </param>
/// <param name="ValueType">
/// The type of its property: <see cref="bool"/>, <see cref="int"/> or <see cref="TimeSpan"/> for an option with a
/// narrower way. Two options with the same way and another type, such as a count and a duration, are told apart by it.
/// </param>
public sealed record MentorRuntimeOption(
    string Name,
    MentorOptionReadAt ReadAt,
    MentorOptionNarrowing Narrowing,
    string? NoNarrowingReason,
    Type ValueType);

/// <summary>
/// The options of <see cref="MentorOptions"/> that can be changed while the application runs, and from when a change
/// applies.
/// <para>
/// The options are one object for the process, the value of <c>IOptions&lt;MentorOptions&gt;</c>. To change one while the
/// application runs, assign its property on that object, and replace a collection rather than change it in place. A
/// turn already running may still read the value from before.
/// </para>
/// <para>
/// Every option listed is a promise, with a test that changes it on a running application and sees the change apply.
/// Every other option is read before the application starts: set it there. One that is not listed may happen to work
/// when changed later; nothing promises it.
/// </para>
/// </summary>
public static class MentorRuntimeOptions
{
    /// <summary>
    /// When MentorAgent reads each option, by the name of its <see cref="MentorOptions"/> property, as the property
    /// declares it. Every property declares it: a new option cannot ship without the decision.
    /// </summary>
    internal static IReadOnlyDictionary<string, MentorOptionReadAt> Declared { get; } =
        Properties()
            .Select(p => (p.Name, Attribute: p.Property.GetCustomAttribute<MentorOptionReadAtAttribute>()))
            .Where(p => p.Attribute is not null)
            .ToFrozenDictionary(p => p.Name, p => p.Attribute!.ReadAt, StringComparer.Ordinal);

    /// <summary>
    /// The properties of <see cref="MentorOptions"/>, in the order it declares them, then those of
    /// <see cref="MentorOptions.AutoMentor"/> that declare when they are read, by their dotted path
    /// (<c>AutoMentor.NavigateToRoutes</c>, story 2036). A property of <see cref="MentorAutoMentorOptions"/> without the
    /// declaration is read at startup, and is in neither <see cref="Declared"/> nor <see cref="Changeable"/>.
    /// </summary>
    private static IEnumerable<(string Name, PropertyInfo Property)> Properties()
    {
        foreach (var p in typeof(MentorOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(p => p.MetadataToken))
            yield return (p.Name, p);
        foreach (var p in typeof(MentorAutoMentorOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(p => p.MetadataToken))
            if (p.GetCustomAttribute<MentorOptionReadAtAttribute>() is not null)
                yield return ($"{nameof(MentorOptions.AutoMentor)}.{p.Name}", p);
    }

    /// <summary>
    /// Every option that can be changed while the application runs, by the name of its <see cref="MentorOptions"/>
    /// property, or by its dotted path for one of <see cref="MentorOptions.AutoMentor"/>
    /// (<c>AutoMentor.NavigateToRoutes</c>): <see cref="MentorOptionReadAt.Session"/> when a change applies to the sessions that begin after it,
    /// <see cref="MentorOptionReadAt.Turn"/> when it applies from the next turn of every session.
    /// </summary>
    public static IReadOnlyDictionary<string, MentorOptionReadAt> Changeable { get; } =
        Declared.Where(d => d.Value != MentorOptionReadAt.Startup)
            .ToFrozenDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal);

    /// <summary>
    /// The options of <see cref="Changeable"/>, in the order <see cref="MentorOptions"/> declares them, each with when it
    /// is read, which way its value narrows what MentorAgent does, and the type of its value.
    /// <para>
    /// The way is for whoever may only tighten what the application's code set, such as a console that changes
    /// options while the application runs: a value is allowed when it is the code's or narrower. An option that is not a
    /// limit — a language, a style, a delegate — has <see cref="MentorOptionNarrowing.None"/> and says why. What a value
    /// below the least does, and the units, are the option's own: read its documentation.
    /// </para>
    /// </summary>
    public static IReadOnlyList<MentorRuntimeOption> ChangeableOptions { get; } =
        [.. Properties()
            .Where(p => Changeable.ContainsKey(p.Name))
            .Select(p => (p.Name, p.Property, Way: p.Property.GetCustomAttribute<MentorOptionNarrowingAttribute>()))
            .Select(p => new MentorRuntimeOption(
                p.Name,
                Changeable[p.Name],
                p.Way?.Narrowing ?? MentorOptionNarrowing.None,
                p.Way?.Reason,
                p.Property.PropertyType))];

    /// <summary>Whether the option named <paramref name="optionName"/>, a property of <see cref="MentorOptions"/>, can be changed while the application runs.</summary>
    /// <param name="optionName">The name of the property, as <c>nameof(MentorOptions.Language)</c> gives it, or the dotted path of one of <see cref="MentorOptions.AutoMentor"/>, as <c>AutoMentor.NavigateToRoutes</c>.</param>
    public static bool IsChangeable(string optionName)
    {
        ArgumentNullException.ThrowIfNull(optionName);
        return Changeable.ContainsKey(optionName);
    }
}

/// <summary>
/// When MentorAgent reads the option: every property of <see cref="MentorOptions"/> carries one, and
/// <see cref="MentorRuntimeOptions.Changeable"/> is made of the ones that are not <see cref="MentorOptionReadAt.Startup"/>.
/// <see cref="MentorOptionReadAt.Session"/> and <see cref="MentorOptionReadAt.Turn"/> are promises: each has a test,
/// named by <c>[Trait("RuntimeOption", name)]</c>, that changes the option on a running application.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
internal sealed class MentorOptionReadAtAttribute(MentorOptionReadAt readAt) : Attribute
{
    public MentorOptionReadAt ReadAt { get; } = readAt;
}

/// <summary>
/// Which way the value of the option narrows what MentorAgent does: every option that can be changed while the
/// application runs carries one, and <see cref="MentorRuntimeOptions.ChangeableOptions"/> gives it. With
/// <see cref="MentorOptionNarrowing.None"/>, <see cref="Reason"/> says why no value is narrower than another.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
internal sealed class MentorOptionNarrowingAttribute(MentorOptionNarrowing narrowing) : Attribute
{
    public MentorOptionNarrowing Narrowing { get; } = narrowing;

    /// <summary>Why no value is narrower than another, in English: only with <see cref="MentorOptionNarrowing.None"/>.</summary>
    public string? Reason { get; set; }
}
