using FluentAssertions;
using Novior.MentorAgent.Abstractions.Interfaces;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Tests.App;
using Novior.MentorAgent.Tests.Harness;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Novior.MentorAgent.Tests.Desktop;

/// <summary>
/// The widget in a WPF or Windows Forms window, inside a <c>BlazorWebView</c>.
///
/// <para>
/// Those templates build a plain <see cref="ServiceCollection"/> in the window's constructor, call
/// <c>AddWpfBlazorWebView()</c> or <c>AddWindowsFormsBlazorWebView()</c> and hand the provider to the web view. That call
/// registers logging and the web view's own <c>NavigationManager</c>, and nothing else: there is no generic host, so no
/// <see cref="IHostEnvironment"/>, no hosted services and no <see cref="AuthenticationStateProvider"/> unless the
/// application adds one. MAUI is not that case: its builder is a host, with an environment that only lacks a content
/// root (BUG-054).
/// </para>
///
/// <para>
/// The container here is that one: the fixture's, without the environment and without the authentication provider.
/// Before the fix the assistant could not be resolved at all, because the skills builder required the environment.
/// </para>
/// </summary>
public sealed class DesktopContainerTests
{
    private static MentorHostFixture Desktop(Action<Novior.MentorAgent.Options.MentorOptions>? configure = null) =>
        MentorHostFixture.Create(configure, withHostEnvironment: false, withAuthenticationState: false);

    [Fact]
    public async Task A_container_without_a_generic_host_resolves_the_assistant()
    {
        await using var host = Desktop();

        host.GetOptional<IHostEnvironment>().Should().BeNull("this is the container a WPF or WinForms window builds");
        host.GetOptional<AuthenticationStateProvider>().Should().BeNull("and the template registers no authentication");

        var resolve = () => host.Orchestrator;

        resolve.Should().NotThrow("AddMentorAgent is documented for any ServiceCollection, and a desktop window has no host");
    }

    [Fact]
    public async Task A_turn_runs_and_answers()
    {
        await using var host = Desktop();
        host.Chat!.Say("Hello from the desktop.");

        (await host.RunTurnAsync("hello")).Should().BeNull();

        host.Chat.Calls.Should().HaveCount(1, "one turn, one model call");
    }

    [Fact]
    public async Task A_tool_the_model_calls_runs_in_the_windows_scope()
    {
        await using var host = Desktop();
        host.Chat!.CallTool("count_open_orders").Say("There are open orders.");

        (await host.RunTurnAsync("how many orders are open?")).Should().BeNull();

        host.Get<TestOrderService>().Invoked.Should().Contain(nameof(TestOrderService.CountOpenOrders),
            "the application's service, registered in the same ServiceCollection, is the one the tool ran on");
        host.Chat.Calls.Should().HaveCount(2, "the turn went on to its reply after the tool");
    }

    [Fact]
    public async Task A_confirmation_is_raised_and_answered_in_the_same_scope()
    {
        // In a window the widget and the orchestrator share the web view's scope, as in Blazor Server: the approval
        // comes from a click handler on that scope, with no HTTP behind it.
        await using var host = Desktop();
        host.Chat!.CallTool("issue_refund", new { orderId = 1001 }).Say("Refunded.");

        ConfirmationRequest? raised = null;
        var state = host.Get<IMentorStateService>();
        state.OnConfirmationRequired += req =>
        {
            raised = req;
            _ = state.ConfirmAsync(req.ActionId);
        };

        (await host.RunTurnAsync("refund order 1001")).Should().BeNull();

        raised.Should().NotBeNull("the user is asked before the action runs, in a window as on a web page");
        raised!.ToolName.Should().Be("issue_refund");
        host.Get<TestOrderService>().Invoked.Should().Contain(nameof(TestOrderService.IssueRefundAsync),
            "the action ran once the user confirmed it");
    }

    [Fact]
    public async Task Navigate_to_waits_for_the_new_pages_SignalReady()
    {
        // The web view's NavigationManager is initialised like a circuit's, and the page calls SignalReady in its
        // OnInitialized, so navigate_to waits for it, as on Blazor Server and in MAUI.
        await using var host = Desktop();
        var page = host.Get<IMentorPageContext>();

        // A wait no signal can miss, for this test only (see PageReadyScopeTests).
        var pages = host.Get<MentorDiscoveryService>().Discover().Pages;
        var orders = pages.FindIndex(p => p.Url == "/orders");
        pages[orders] = pages[orders] with { ReadyTimeout = 30_000 };

        var signalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signalledBeforeTheTurnWentOn = false;
        host.Get<IMentorStateService>().OnNavigationRequested += url => _ = Task.Run(async () =>
        {
            await Task.Delay(200);
            signalled.TrySetResult();
            page.SignalReady();
        });
        host.Chat!.CallTool("navigate_to", new { url = "/orders" })
            .Respond((_, _) =>
            {
                signalledBeforeTheTurnWentOn = signalled.Task.IsCompleted;
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Here are your orders."));
            });

        (await host.RunTurnAsync("show me the orders")).Should().BeNull();

        host.Logs.Records.Should().Contain(r => r.Message.Contains("Waiting for SignalReady on /orders", StringComparison.Ordinal),
            "the window's scope is one the page can signal in");
        signalledBeforeTheTurnWentOn.Should().BeTrue("navigate_to returned only once the page had signalled");
        host.Logs.HasWarning("SignalReady timeout").Should().BeFalse(host.Logs.WarningText);
    }

    [Fact]
    public async Task A_relative_skills_folder_resolves_against_the_application_directory()
    {
        // Without an environment there is no content root, so a relative SkillsFolder resolves where a desktop app's
        // Content and CopyToOutputDirectory files land: the application directory, as for MAUI (BUG-054).
        var dir = Path.Combine(AppContext.BaseDirectory, "DesktopSkills");
        Directory.CreateDirectory(Path.Combine(dir, "desk-promo"));
        await File.WriteAllTextAsync(
            Path.Combine(dir, "desk-promo", "SKILL.md"),
            "# Desk promotions\n\nHow to apply a seasonal discount to the catalogue.\n");

        try
        {
            await using var host = Desktop(o =>
            {
                o.EnableSkills = true;
                o.SkillsFolder = "DesktopSkills";
            });

            var skills = await host.Get<MentorSkillsBuilder>().BuildAsync();

            skills.Select(s => s.Name).Should().Contain("desk-promo");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Without_a_host_an_invalid_configuration_is_reported_when_the_assistant_is_first_resolved()
    {
        // ValidateOnStart needs a host to start. Without one the options are validated the first time they are read,
        // which is when the window builds the widget: the error is Validate()'s, not a missing service.
        await using var host = Desktop(o => o.ScanAssemblies = []);

        var resolve = () => host.Orchestrator;

        resolve.Should().Throw<InvalidOperationException>().WithMessage("*ScanAssemblies*");
    }
}
