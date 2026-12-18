using System.Globalization;
using System.Reflection;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Novior.MentorAgent.Analyzers;
using Novior.MentorAgent.Options;
using Xunit;

namespace Novior.MentorAgent.Tests.Analyzers;

/// <summary>
/// Story 1557 — MENTORAR003 (<c>fluent.method-must-exist</c>): a registration of <c>MentorOptions.Actions</c> that stops the
/// application when it starts is a warning on the method's name. The same code is then registered for real, and the
/// warnings fall exactly on the registrations that throw, with the words of their exception.
/// </summary>
public sealed class ActionRegistrationAnalyzerTests
{
    private const string Prefix = "This registration stops the application when it starts: ";

    // One registration per method, so that each one can be run alone.
    private const string Registrations = """
        using Novior.MentorAgent.Options;

        public interface IOrders { string List(); }

        public abstract class OrdersBase { public string List() => ""; }

        public static class OrderMath { public static int Sum() => 0; }

        public struct Point { public void Move() { } }

        public class Repository<T> { public string Find() => ""; }

        public class Orders
        {
            public string List() => "";
            public string Find(int id) => "";
            public string Find(string code) => "";
            public static string Statistics() => "";
            public string Convert<T>() => "";
            internal string Archive() => "";
            public string Name { get; set; } = "";
        }

        public class SpecialOrders : Orders
        {
            public string Rush() => "";
        }

        public static class Registrations
        {
            public static void ListByName(MentorActionRegistrations actions) => actions.Add<Orders>(nameof(Orders.List), a => a.Describe("Lists"));
            public static void ListByType(MentorActionRegistrations actions) => actions.Add(typeof(Orders), "List", a => a.Describe("Lists"));
            public static void ClosedGeneric(MentorActionRegistrations actions) => actions.Add<Repository<Orders>>("Find", a => a.Describe("Finds"));
            public static void Declared(MentorActionRegistrations actions) => actions.Add<SpecialOrders>("Rush", a => a.Describe("Rushes"));
            public static void Missing(MentorActionRegistrations actions) => actions.Add<Orders>("Lst", a => a.Describe("Lists"));
            public static void Inherited(MentorActionRegistrations actions) => actions.Add<SpecialOrders>(nameof(Orders.List), a => a.Describe("Lists"));
            public static void Internal(MentorActionRegistrations actions) => actions.Add<Orders>("Archive", a => a.Describe("Archives"));
            public static void Accessor(MentorActionRegistrations actions) => actions.Add<Orders>("get_Name", a => a.Describe("Names"));
            public static void Overloaded(MentorActionRegistrations actions) => actions.Add<Orders>(nameof(Orders.Find), a => a.Describe("Finds"));
            public static void Static(MentorActionRegistrations actions) => actions.Add<Orders>(nameof(Orders.Statistics), a => a.Describe("Counts"));
            public static void Generic(MentorActionRegistrations actions) => actions.Add<Orders>(nameof(Orders.Convert), a => a.Describe("Converts"));
            public static void Interface(MentorActionRegistrations actions) => actions.Add<IOrders>("List", a => a.Describe("Lists"));
            public static void Abstract(MentorActionRegistrations actions) => actions.Add(typeof(OrdersBase), "List", a => a.Describe("Lists"));
            public static void StaticClass(MentorActionRegistrations actions) => actions.Add(typeof(OrderMath), "Sum", a => a.Describe("Sums"));
            public static void Struct(MentorActionRegistrations actions) => actions.Add(typeof(Point), "Move", a => a.Describe("Moves"));
            public static void OpenGeneric(MentorActionRegistrations actions) => actions.Add(typeof(Repository<>), "Find", a => a.Describe("Finds"));
        }
        """;

    private static Task<IReadOnlyList<Diagnostic>> RunAsync(string source, bool referenceMentorAgent = true)
        => AnalyzerHarness.RunAsync(new ActionRegistrationAnalyzer(), source, referenceMentorAgent);

    /// <summary>What the warning says about the registration: the first sentence of the exception it announces.</summary>
    private static string Reason(Diagnostic diagnostic)
    {
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        message.Should().StartWith(Prefix).And.EndWith(" (rule fluent.method-must-exist).");
        return message[Prefix.Length..message.IndexOf(". Actions.Add names", StringComparison.Ordinal)];
    }

    [Fact]
    [Trait("Rule", "fluent.method-must-exist")]
    public async Task A_registration_that_stops_the_application_is_a_warning_on_the_method_name()
    {
        var diagnostics = await RunAsync(Registrations);

        diagnostics.Should().OnlyContain(d => d.Id == "MENTORAR003" && d.Severity == DiagnosticSeverity.Warning
                                              && d.Descriptor.HelpLinkUri.EndsWith("/ACTION-RULES.md", StringComparison.Ordinal));
        diagnostics.ToDictionary(AnalyzerHarness.MethodOf, Reason).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["Registrations.Missing"] = "Orders declares no public method Lst",
            ["Registrations.Inherited"] = "SpecialOrders declares no public method List",
            ["Registrations.Internal"] = "Orders declares no public method Archive",
            ["Registrations.Accessor"] = "Orders declares no public method get_Name",
            ["Registrations.Overloaded"] = "Orders declares 2 public methods named Find",
            ["Registrations.Static"] = "Orders.Statistics is static",
            ["Registrations.Generic"] = "Orders.Convert is generic",
            ["Registrations.Interface"] = "IOrders is not a concrete class",
            ["Registrations.Abstract"] = "OrdersBase is not a concrete class",
            ["Registrations.StaticClass"] = "OrderMath is not a concrete class",
            ["Registrations.Struct"] = "Point is not a concrete class",
            ["Registrations.OpenGeneric"] = "Repository`1 is not a concrete class",
        });

        diagnostics.Select(d => d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan))
            .Should().Contain(["\"Lst\"", "nameof(Orders.Find)"], "the warning is on the name, where the fix goes");
    }

    [Fact]
    [Trait("Rule", "fluent.method-must-exist")]
    public async Task A_name_or_a_class_known_only_when_the_application_runs_is_left_to_the_check_at_startup()
    {
        var diagnostics = await RunAsync("""
            using System;
            using Novior.MentorAgent.Options;

            public class Orders { public string List() => ""; }

            public static class Registrations
            {
                public static void ByVariable(MentorActionRegistrations actions, string name) => actions.Add<Orders>(name, a => a.Describe("Lists"));
                public static void ByType(MentorActionRegistrations actions, Type type) => actions.Add(type, "Lst", a => a.Describe("Lists"));
                public static void ByTypeParameter<T>(MentorActionRegistrations actions) where T : class => actions.Add<T>("Lst", a => a.Describe("Lists"));
            }
            """);

        diagnostics.Should().BeEmpty("a name or a class held in a variable is checked when the application starts");
    }

    [Fact]
    [Trait("Rule", "fluent.method-must-exist")]
    public async Task A_method_of_the_same_name_on_another_class_is_not_checked()
    {
        const string lookalike = """
            namespace Shop
            {
                public sealed class MentorActionRegistrations
                {
                    public MentorActionRegistrations Add<T>(string method, System.Action<object> configure) => this;
                }

                public class Orders { }

                public static class Registrations
                {
                    public static void Missing(MentorActionRegistrations actions) => actions.Add<Orders>("Lst", _ => { });
                }
            }
            """;

        (await RunAsync(lookalike)).Should().BeEmpty("the class is not Novior.MentorAgent's");
        (await RunAsync(lookalike, referenceMentorAgent: false)).Should().BeEmpty("a project without MentorAgent has nothing to check");
    }

    [Fact]
    [Trait("Rule", "fluent.method-must-exist")]
    public async Task The_warnings_fall_exactly_on_the_registrations_that_throw_when_the_application_starts_with_their_words()
    {
        var warned = (await RunAsync(Registrations))
            .ToDictionary(d => AnalyzerHarness.MethodOf(d)["Registrations.".Length..], Reason);

        var cases = AnalyzerHarness.Load(Registrations).GetType("Registrations")!
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        var thrown = new Dictionary<string, string>();
        foreach (var registration in cases)
        {
            var actions = new MentorOptions { AppName = "AnalyzerParity", ScanAssemblies = [] }.Actions;
            try
            {
                registration.Invoke(null, [actions]);
            }
            catch (TargetInvocationException e) when (e.InnerException is ArgumentException exception)
            {
                thrown[registration.Name] = exception.Message;
            }
        }

        thrown.Keys.Should().BeEquivalentTo(warned.Keys, "a warning for every registration that stops the application, and for no other");
        foreach (var (name, reason) in warned)
            thrown[name].Should().StartWith($"[MentorAgent] Actions: {reason}. ", "the warning says what the exception says");
        thrown.Count.Should().BeLessThan(cases.Length, "registrations the application accepts are run as well");
    }
}
