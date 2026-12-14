using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Blazor.Services;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Extensions;
using Novior.MentorAgent.Tests.Fakes;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Pages;

/// <summary>
/// Story 1863 — the WebAssembly client of Novior.MentorAgent.Blazor answers the UI actions it runs for the hub: it says
/// it does with its page context, runs the action of its page for <c>UIActionRun</c>, and sends the outcome with
/// <c>POST /mentor/ui-action-result</c>. The gate reads the action executed when the page ran it, and failed, with the
/// type of the exception, when the page threw. The protocol on its own is <c>Server/HubUIActionGateTests</c>.
/// </summary>
public sealed class UIActionHubTests
{
    /// <summary>The WebAssembly client runs no JavaScript for a UI action.</summary>
    private sealed class NoJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => throw new InvalidOperationException("No JavaScript in these tests.");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => throw new InvalidOperationException("No JavaScript in these tests.");
    }

    private static readonly TimeSpan Turn = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "page.gated")]
    public async Task The_WebAssembly_client_runs_the_UI_action_and_the_gate_reads_what_the_page_did(bool throws)
    {
        var observer = new RecordingActionObserver();
        await using var app = await ServerAppFactory.CreateAsync(o => o.MemoryAutoCapture = false,
            configureServices: s => s.AddMentorActionObserver(observer));
        app.Chat.CallTool("select_order", new { parameter = 1002 }).Say(throws ? "I could not." : "Selected.");

        await using var client = RecipeHubTests.WasmClient(app, new NoJs(), uri: null);
        var selected = new List<string?>();
        client.GetRequiredService<IMentorPageContext>().RegisterUIActionAsync("select_order", "Selects an order in the grid",
            parameter =>
            {
                lock (selected) selected.Add(parameter?.ToString());
                return throws ? Task.FromException(new InvalidOperationException("Order 1002 of Anna Rossi is locked.")) : Task.CompletedTask;
            },
            "integer: order id");

        client.GetRequiredService<IMentorStateService>().Should().BeOfType<WasmMentorStateService>("it answers UIActionRun");
        var hub = client.GetRequiredService<Novior.MentorAgent.Blazor.Hub.MentorHubClient>();
        await hub.StartAsync();
        await client.GetRequiredService<IMentorOrchestrator>().SendMessageAsync("seleziona l'ordine 1002").WaitAsync(Turn);
        await app.Services.GetRequiredService<MentorActionDecisions>().FlushAsync();

        selected.Should().Equal(["1002"], "the page ran the action once, with the model's parameter");
        if (throws)
        {
            observer.Steps("select_order").Should().Equal(["Allowed/allowed", "Failed/exception"]);
            var failed = observer.Seen.Single(d => d.Outcome == MentorActionOutcome.Failed);
            failed.ExceptionType.Should().Be(typeof(InvalidOperationException).FullName);
            failed.ToString().Should().NotContain("Anna Rossi", "the client sends the type of the exception, never its message");
        }
        else
        {
            observer.Steps("select_order").Should().Equal(["Allowed/allowed", "Executed/completed"]);
        }
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException), "System.InvalidOperationException")]
    [InlineData(typeof(KeyNotFoundException), "System.Collections.Generic.KeyNotFoundException")]
    [Trait("Rule", "page.gated")]
    public void The_type_the_client_sends_is_one_the_server_takes(Type type, string expected)
        => WasmMentorStateService.ClientExceptionType((Exception)Activator.CreateInstance(type)!).Should().Be(expected);

    [Fact]
    [Trait("Rule", "page.gated")]
    public void The_type_of_a_generic_or_nested_exception_loses_what_is_not_an_identifier()
        => WasmMentorStateService.ClientExceptionType(new Generic<int>.Nested())
            .Should().MatchRegex("^[A-Za-z0-9_.]{1,128}$").And.Contain("Generic1Nested");

    private static class Generic<T>
    {
        internal sealed class Nested : Exception;
    }
}
