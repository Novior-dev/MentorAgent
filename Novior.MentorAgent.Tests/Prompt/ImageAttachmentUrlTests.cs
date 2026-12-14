using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Novior.MentorAgent.Abstractions.Models;
using Novior.MentorAgent.Core;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Prompt;

/// <summary>
/// BUG-303 — the URL of an image attachment comes from the user and is sent to the model, which may repeat it in an
/// error: it has a limit of length, as inline data has one of size.
/// </summary>
public sealed class ImageAttachmentUrlTests
{
    [Fact]
    public async Task An_image_url_past_its_limit_is_not_sent_and_one_at_the_limit_is_BUG_303()
    {
        await using var host = MentorHostFixture.Create(o =>
        {
            o.EnableImageInput = true;
            o.MemoryAutoCapture = false;
        });
        host.Auth.SignIn("ada", "Manager", "Admin");
        host.Chat!.SayRepeatedly("ok", times: 2);
        var atTheLimit = "https://img.test/" + new string('a', MentorOrchestrator.MaxImageUrlLength - "https://img.test/".Length);
        var past = atTheLimit + "a";

        await host.Orchestrator.SendMessageAsync("What is this?", [new MentorAttachment { MimeType = "image/png", Url = past }]);
        await host.Orchestrator.SendMessageAsync("And this?", [new MentorAttachment { MimeType = "image/png", Url = atTheLimit }]);

        var turns = host.Chat.Calls.Where(c => c.ToolNames.Contains("navigate_to"))
            .Select(c => c.Messages.Last(m => m.Role == ChatRole.User)).ToList();
        turns.Should().HaveCount(2);
        turns[0].Contents.OfType<UriContent>().Should().BeEmpty("a URL past the limit is not sent");
        turns[0].Contents.OfType<TextContent>().Should().Contain(t => t.Text.Contains("What is this?"), "the turn still goes");
        turns[1].Contents.OfType<UriContent>().Should().ContainSingle()
            .Which.Uri.OriginalString.Should().Be(atTheLimit);
        host.Logs.ScopedRecords.Where(r => r.Level == LogLevel.Warning && r.Message.Contains("Image attachment rejected"))
            .Should().ContainSingle()
            .Which.Message.Should().Contain((MentorOrchestrator.MaxImageUrlLength + 1).ToString())
            .And.NotContain("img.test", "the log has the length, never the URL");
    }
}
