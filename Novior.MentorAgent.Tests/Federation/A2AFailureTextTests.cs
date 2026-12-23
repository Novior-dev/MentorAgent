using A2A;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using Novior.MentorAgent.Extensions;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Federation;

/// <summary>
/// BUG-316 — a task of another agent that fails with an exception is reported to the caller as failed, never with the
/// exception's text: the caller is another program, on another machine, and the text can carry what only this
/// application should see (CWE-209). The cause stays in this application's log.
/// </summary>
public sealed class A2AFailureTextTests
{
    private const string Secret = "Server=db01.internal;Password=hunter2";

    [Fact]
    public async Task A_task_that_fails_with_an_exception_tells_the_caller_it_failed_and_not_why()
    {
        // The application's OnException throws while the turn reports a provider's failure: the exception leaves the
        // turn and reaches the A2A handler, as any exception the turn does not handle would.
        await using var app = await ServerAppFactory.CreateAsync(
            configure: o =>
            {
                o.A2AServerEnabled = true;
                o.A2AServerUrl = "http://localhost/a2a";
                o.MemoryAutoCapture = false;
                o.OnException = _ => throw new InvalidOperationException($"The error page could not be read ({Secret}).");
            },
            configureApp: a => a.UseEndpoints(e => e.MapMentorAgentA2A()));
        app.Chat.ThrowOnNextCall = new HttpRequestException("The model did not answer.");

        var card = await new A2A.A2ACardResolver(new Uri("http://localhost"), app.Client).GetAgentCardAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var response = await A2A.A2AClientFactory.Create(card, app.Client)
            .SendMessageAsync("how many orders are open?", A2A.Role.User, null, deadline.Token);

        response.Task?.Status?.State.Should().Be(A2A.TaskState.Failed);
        var text = string.Join("", (response.Task?.Status?.Message?.Parts ?? []).Select(p => p.Text));
        text.Should().Be("Error: this agent could not complete the request.");
        text.Should().NotContain("hunter2").And.NotContain("db01");
        app.Logs.ExceptionsByLevel.Should().Contain(e => e.Level == LogLevel.Error && e.Exception.Message.Contains(Secret),
            "the cause is in the application's log");
    }
}
