# MentorAgent

[![NuGet](https://img.shields.io/nuget/v/Novior.MentorAgent.svg)](https://www.nuget.org/packages/Novior.MentorAgent)
[![Downloads](https://img.shields.io/nuget/dt/Novior.MentorAgent.svg)](https://www.nuget.org/packages/Novior.MentorAgent)
[![License: Apache-2.0](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)

An AI model that calls your app's methods must respect your users' roles and ask before it changes data.
MentorAgent enforces both in your application, not in the prompt.

<p align="center">
  <img src="docs/images/widget-confirmation.png" width="400"
  alt="The MentorAgent chat widget asking the user to confirm a note on case C-2026-0102, with Cancel and Confirm buttons.">
</p>

MentorAgent is an open-source .NET library that puts AI agents inside your applications, under your rules: your C#
methods become tools, and on each one you declare which roles may use it and whether the user must confirm it first.
Use the ready-made chat widget in Blazor and MAUI, or connect any front end (React, Angular, Vue, mobile) over SignalR
or SSE; AI assistants and other agents reach the same tools over MCP and A2A.

- **Roles, checked twice.** An action that requires a role is offered to the model only when the signed-in user
  holds it, and the call is checked again before it runs.
- **Writes ask by default.** A `[MentorAction]` that declares neither `ReadOnly` nor `RequiresConfirmation` waits
  for the user to confirm it in the chat.
- **The same checks on every entry point.** The widget, the SignalR hub, the SSE endpoint, MCP and A2A apply the
  same rules. MCP and A2A callers cannot confirm: an action that asks for confirmation is left out of `/mcp` and
  of the A2A card, and a call that would need a confirmation is refused.
- **A record of the decisions.** What was allowed, refused, confirmed or stopped reaches your
  `IMentorActionObserver`, for logs and audit trails.
- **The rest in the same setup.** Multi-agent teams, RAG, memory and cost control are configured in the same
  `AddMentorAgent()` call.

**Requirements:** .NET 10, and a model behind an `IChatClient` (Microsoft.Extensions.AI): Azure OpenAI, OpenAI,
Ollama, any provider that offers one.

**Website:** [mentoragent.net](https://mentoragent.net) · **Documentation:** [docs.mentoragent.net](https://docs.mentoragent.net) · **Blog:** [mentoragent.net/blog](https://mentoragent.net/blog)

[![Open in GitHub Codespaces](https://github.com/codespaces/badge.svg)](https://codespaces.new/Novior-dev/MentorAgent?quickstart=1)

Try the [demo](demo/) in your browser with nothing installed: the button opens it in GitHub Codespaces. The codespace
runs on your own GitHub account, and its hours count against your Codespaces quota.

## What it adds to Microsoft Agent Framework

MentorAgent is built on Microsoft Agent Framework, which gives agents, workflows and the protocols. MentorAgent adds
what an application needs around them: roles declared on each method and checked on every call, a confirmation
before an action changes data, a ready-made chat widget for Blazor and MAUI, and the same methods served over MCP
and A2A under the same rules. It builds on `Microsoft.Agents.AI` and `Microsoft.Agents.AI.Workflows` 1.28.0 and
`Microsoft.Extensions.AI` 11.1.0, and uses their types as they are, with no fork and no change: you give it the
`IChatClient` or the `AIAgent` you already have. More in
[MentorAgent and Microsoft Agent Framework](https://mentoragent.net/blog/mentoragent-and-microsoft-agent-framework).

## Which package

| You are building | Install |
|---|---|
| A Blazor Server app, or a .NET MAUI Blazor Hybrid app | `Novior.MentorAgent` |
| The client project of a Blazor WebAssembly or Auto app | `Novior.MentorAgent.Blazor`, with `Novior.MentorAgent.Server` on the server |
| Any other frontend (React, Angular, Vue, mobile), a Web API or a headless backend; an MCP server or an A2A agent | `Novior.MentorAgent.Server` |
| Specialist agents defined in YAML | `Novior.MentorAgent.Declarative`, next to the others |

`Novior.MentorAgent.Abstractions` comes with them: you never install it yourself.

## Quick start

```bash
dotnet add package Novior.MentorAgent
dotnet add package Microsoft.Extensions.AI.OpenAI
```

```csharp
// Program.cs — using Microsoft.Extensions.AI; using Novior.MentorAgent.Extensions;
builder.Services.AddScoped<OrderService>();
builder.Services.AddMentorAgent(options =>
{
    options.AppName        = "Orders";
    options.ChatClient     = new OpenAI.Chat.ChatClient("gpt-4.1-mini", builder.Configuration["OpenAI:Key"]).AsIChatClient();
    options.ScanAssemblies = [typeof(Program).Assembly];
});

// OrderService.cs — using Novior.MentorAgent.Attributes;
public class OrderService
{
    [MentorAction(Description = "Cancels an order", RequiresConfirmation = true, RequiredRoles = ["Manager"])]
    public Task<bool> CancelOrderAsync(int orderId, string reason) { ... }
}
```

```razor
@* MainLayout.razor, in an interactive app — @using Novior.MentorAgent.Abstractions.Components *@
<ChatWidget />
```

Ask the widget to cancel an order: the assistant offers `CancelOrderAsync` only to a signed-in user with the
`Manager` role, and runs it only after that user confirms in the widget. In an app with no sign-in yet nobody has
that role, so the action is never offered: take `RequiredRoles` out while you try it, and put it back once users sign
in. How roles and confirmations add up is in [ACTION-RULES.md](ACTION-RULES.md).

## Start from a template

A clone of this repository has a `dotnet new` template, [templates/mentoragent-blazor](templates/mentoragent-blazor):
a Blazor Server helpdesk with MentorAgent inside, and a test project.

```bash
dotnet new install templates/mentoragent-blazor      # from a clone of this repository
dotnet new mentoragent-blazor -n Helpdesk
cd Helpdesk
dotnet user-secrets set "Assistant:ApiKey" "<your key>" --project Helpdesk
dotnet run --project Helpdesk
```

The app keeps five tickets in memory and has three actions: `list_open_tickets` reads, `assign_ticket` asks for
a confirmation, and `close_ticket` asks for one too and needs the `Agent` role. A test sign-in at the top of the
page switches between Alex, an `Agent`, and Sam, who has no role and is never offered `close_ticket`; replace
`TestSignIn` with your application's authentication. The model comes from the `Assistant` section of the
configuration: `Model` (default `gpt-4.1-mini`), `ApiKey` in the user secrets, and `Endpoint`, empty for OpenAI
or the address of an OpenAI-compatible service, Azure OpenAI included. Without a key the app starts and the
page says what is missing.

`dotnet test` runs three tests with no key and no network: a scripted model drives the same assistant through
`MentorEvaluator.RunConversationsAsync` — Alex closes a ticket after confirming, the same request with the
default no leaves it open, and Sam is never offered `close_ticket`.

The template is not a NuGet package yet: install it from a clone.

## Learn more

- **Documentation:** [docs.mentoragent.net](https://docs.mentoragent.net)
- **Website:** [mentoragent.net](https://mentoragent.net)
- **The full reference:** [the package README](Novior.MentorAgent/README.md) — every option, the gate, agents,
  MCP, A2A and the AutoMentor; [nuget.org](https://www.nuget.org/packages/Novior.MentorAgent) shows a short page
  with the quick start
- **A running example:** the [demo](demo/), a small expense-claims app with MentorAgent inside
- **Help and contributions:** [SUPPORT.md](SUPPORT.md), [CONTRIBUTING.md](CONTRIBUTING.md),
  [CODE_OF_CONDUCT.md](.github/CODE_OF_CONDUCT.md)
- **Vulnerabilities:** [SECURITY.md](SECURITY.md) — privately, never in a public issue
- **Security and privacy:** [THREAT-MODEL.md](THREAT-MODEL.md) — who can attack and what the library does about
  it; [PRIVACY.md](PRIVACY.md) — what stays in your application and what leaves;
  [the risks of LLM applications](docs/llm-risk-map.md)
- **Accessibility:** [ACCESSIBILITY.md](ACCESSIBILITY.md) — what the widget meets, how it was tested, its limits, and
  where to report a barrier
- **Action rules:** [ACTION-RULES.md](ACTION-RULES.md) — which methods become actions, and how roles
  and confirmations add up
- **What changed:** [CHANGELOG.md](CHANGELOG.md)
- **Run-time promises:** in the package README,
  [YAML agents](Novior.MentorAgent/README.md#declarative-agents-yaml) loaded while the application runs, and
  [the options that may change while it runs](Novior.MentorAgent/README.md#changing-options-while-the-application-runs)

## License

Apache License 2.0: see [LICENSE](LICENSE) and [NOTICE](NOTICE). "MentorAgent" and its logo are trademarks: see
[TRADEMARKS.md](TRADEMARKS.md) for how they can be used.
