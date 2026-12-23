using System.Security.Claims;
using FluentAssertions;
using Novior.MentorAgent.Memory;
using Novior.MentorAgent.Tests.App;
using Novior.MentorAgent.Tests.Harness;
using Xunit;

namespace Novior.MentorAgent.Tests.Desktop;

/// <summary>
/// Story 1305 — who the user is in a WPF or Windows Forms window, with no HTTP and no Novior.MentorAgent.Server.
///
/// <para>
/// A desktop application says who is using it the way any Blazor host does: it registers its own
/// <c>AuthenticationStateProvider</c> (one built from the Windows identity, or from its own sign-in) and raises
/// <c>NotifyAuthenticationStateChanged</c> when that changes. MentorAgent reads it in the window's scope: a role-gated
/// action is offered and runs for a user with the role, is left out and refused for anyone else, and stays closed when
/// the application registers no provider at all. The reading is per turn, so a sign-in in the window counts from the
/// next message.
/// </para>
///
/// <para>
/// The container is the one <see cref="DesktopContainerTests"/> builds: no generic host. The provider is the fixture's,
/// a singleton, as a window's would be. <c>export_ledger</c> needs the Admin role and asks for no confirmation.
/// </para>
/// </summary>
public sealed class DesktopIdentityTests
{
    private const string Ledger = "export_ledger";

    private static MentorHostFixture Desktop(bool withAuthentication = true, Action<Novior.MentorAgent.Options.MentorOptions>? configure = null) =>
        MentorHostFixture.Create(configure, withHostEnvironment: false, withAuthenticationState: withAuthentication);

    private static int Exports(MentorHostFixture host) =>
        host.Get<TestOrderService>().Invoked.Count(i => i == nameof(TestOrderService.ExportLedger));

    [Fact]
    public async Task A_user_with_the_role_is_offered_the_action_and_it_runs()
    {
        await using var host = Desktop();
        host.Auth.SignIn("ada", "Admin");
        host.Chat!.CallTool(Ledger).Say("Exported.");

        (await host.RunTurnAsync("export the ledger")).Should().BeNull();

        host.FirstToolsSent.Should().Contain(Ledger, "the application's provider says the user has the role");
        Exports(host).Should().Be(1);
    }

    [Fact]
    public async Task A_user_without_the_role_is_not_offered_the_action_and_a_call_is_refused()
    {
        await using var host = Desktop();
        host.Auth.SignIn("bob", "Clerk");
        host.Chat!.CallTool(Ledger).Say("You cannot export the ledger.");

        (await host.RunTurnAsync("export the ledger")).Should().BeNull("a refusal is an answer, not an error");

        host.FirstToolsSent.Should().NotContain(Ledger, "an action the user may not run is left out of the turn (BUG-200)");
        Exports(host).Should().Be(0, "a call the model makes anyway reaches no method");
    }

    [Fact]
    public async Task Without_an_authentication_provider_a_role_gated_action_stays_closed()
    {
        // The window's template registers none. "No authentication" must not read as "no restrictions".
        await using var host = Desktop(withAuthentication: false);
        host.Chat!.CallTool(Ledger).Say("You cannot export the ledger.");

        (await host.RunTurnAsync("export the ledger")).Should().BeNull();

        host.FirstToolsSent.Should().NotContain(Ledger);
        Exports(host).Should().Be(0);
    }

    [Fact]
    public async Task A_sign_in_in_the_window_counts_from_the_next_message()
    {
        await using var host = Desktop();
        host.Chat!.Say("Hello.")
                  .CallTool(Ledger).Say("Exported.");

        (await host.RunTurnAsync("hello")).Should().BeNull();
        var before = host.Chat.Calls[0].ToolNames;

        // The application's sign-in: its provider changes the user and raises NotifyAuthenticationStateChanged.
        host.Auth.SignIn("ada", "Admin");
        (await host.RunTurnAsync("export the ledger")).Should().BeNull();

        before.Should().NotContain(Ledger, "nobody was signed in on the first message");
        host.Chat.Calls[1].ToolNames.Should().Contain(Ledger, "the roles are read for each turn, not when the window opened");
        Exports(host).Should().Be(1);
    }

    [Fact]
    public async Task A_signed_out_user_loses_the_action_on_the_next_message()
    {
        await using var host = Desktop();
        host.Auth.SignIn("ada", "Admin");
        host.Chat!.CallTool(Ledger).Say("Exported.")
                  .CallTool(Ledger).Say("You cannot export the ledger.");

        await host.RunTurnAsync("export the ledger");
        var secondTurn = host.Chat.Calls.Count;
        host.Auth.SignOut();
        await host.RunTurnAsync("export it again");

        // Two readings of the user, both per turn: what the model is offered, and the gate that runs a call (a model
        // can still call an action it was not offered). Each is checked on its own.
        host.Chat.Calls[0].ToolNames.Should().Contain(Ledger, "ada was signed in with the role on the first message");
        host.Chat.Calls[secondTurn].ToolNames.Should().NotContain(Ledger, "the offer is read again after the sign-out");
        Exports(host).Should().Be(1, "the gate refused the second call, which came after the sign-out");
    }

    [Fact]
    public async Task A_Windows_shaped_identity_gets_its_roles_and_its_own_memory()
    {
        // What a provider built from WindowsIdentity.GetCurrent() gives: an authenticated identity with the account name
        // and the SID, and no NameIdentifier, with the application's roles added as role claims. Memory is keyed by the
        // name (MentorUserKey), so it follows the Windows account from one run of the application to the next.
        await using var host = Desktop(configure: o =>
        {
            o.UseMemoryContext = true;
            o.MemoryAutoCapture = false;
        });
        host.Auth.SignInWith(
            new Claim(ClaimTypes.Name, @"CONTOSO\ada"),
            new Claim(ClaimTypes.PrimarySid, "S-1-5-21-1004336348-1177238915-682003330-512"),
            new Claim(ClaimTypes.Role, "Admin"));
        host.Chat!.CallTool("remember", new { key = "favourite_report", value = "monthly sales" })
                  .CallTool(Ledger).Say("Noted, and exported.");

        (await host.RunTurnAsync("I like the monthly sales report; export the ledger")).Should().BeNull();

        Exports(host).Should().Be(1, "the role claim is read whatever else the identity carries");
        (await host.Get<IMentorMemoryStore>().GetAsync(@"name:CONTOSO\ada", "favourite_report"))
            .Should().Be("monthly sales", "the fact is the Windows user's, not the session's");
    }
}
