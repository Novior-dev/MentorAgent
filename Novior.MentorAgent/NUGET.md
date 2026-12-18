# MentorAgent

An AI model that calls your app's methods must respect your users' roles and ask before it changes data.
MentorAgent enforces both in your application, not in the prompt.

![The MentorAgent chat widget asking the user to confirm a note on case C-2026-0102,
with Cancel and Confirm buttons.][widget]

[widget]: https://raw.githubusercontent.com/Novior-dev/MentorAgent/main/docs/images/widget-confirmation-400.png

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

**Requirements:** .NET 10, and a model behind an `IChatClient` (Microsoft.Extensions.AI): Azure OpenAI, OpenAI,
Ollama, any provider that offers one.

[![Open in GitHub Codespaces](https://img.shields.io/badge/Open%20in-GitHub%20Codespaces-blue?logo=github)](https://codespaces.new/Novior-dev/MentorAgent?quickstart=1)

Try the [demo](https://github.com/Novior-dev/MentorAgent/tree/main/demo) in your browser with nothing installed: the
button opens it in GitHub Codespaces. The codespace runs on your own GitHub account, and its hours count against your
Codespaces quota.

## What it adds to Microsoft Agent Framework

MentorAgent is built on Microsoft Agent Framework, which gives agents, workflows and the protocols. MentorAgent adds
what an application needs around them: roles declared on each method and checked on every call, a confirmation
before an action changes data, a ready-made chat widget for Blazor and MAUI, and the same methods served over MCP
and A2A under the same rules. More in
[MentorAgent and Microsoft Agent Framework](https://mentoragent.net/blog/mentoragent-and-microsoft-agent-framework).

## Which package

| You are building | Install |
|---|---|
| A Blazor Server app, or a .NET MAUI Blazor Hybrid app | `Novior.MentorAgent` (this package) |
| The client project of a Blazor WebAssembly or Auto app | [`Novior.MentorAgent.Blazor`](https://www.nuget.org/packages/Novior.MentorAgent.Blazor), with [`Novior.MentorAgent.Server`](https://www.nuget.org/packages/Novior.MentorAgent.Server) on the server |
| Any other frontend (React, Angular, Vue, mobile), a Web API or a headless backend; an MCP server or an A2A agent | [`Novior.MentorAgent.Server`](https://www.nuget.org/packages/Novior.MentorAgent.Server) |
| Specialist agents defined in YAML | [`Novior.MentorAgent.Declarative`](https://www.nuget.org/packages/Novior.MentorAgent.Declarative), next to the others |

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
`Manager` role, and runs it only after that user confirms in the widget.

## Learn more

- **The full reference:** [the package's README on GitHub](https://github.com/Novior-dev/MentorAgent/blob/main/Novior.MentorAgent/README.md):
  every option, the gate, policies and observers, agents and teams, RAG, memory, MCP, A2A and the AutoMentor
- **Documentation:** [docs.mentoragent.net](https://docs.mentoragent.net) · **Website:** [mentoragent.net](https://mentoragent.net)
- **Action rules:** [ACTION-RULES.md](https://github.com/Novior-dev/MentorAgent/blob/main/ACTION-RULES.md)
- **What changed:** the release notes of this version, and
  [CHANGELOG.md](https://github.com/Novior-dev/MentorAgent/blob/main/CHANGELOG.md)
- **Upgrading from `MentorAgent.*` 1.0.0-rc.15 or earlier:** the packages are now `Novior.MentorAgent.*`; see
  [the migration guide](https://github.com/Novior-dev/MentorAgent/blob/main/Novior.MentorAgent/README.md#migrating-from-the-mentoragent-packages)
- **Vulnerabilities:** [SECURITY.md](https://github.com/Novior-dev/MentorAgent/blob/main/SECURITY.md)

Apache License 2.0. "MentorAgent" and its logo are trademarks: see
[TRADEMARKS.md](https://github.com/Novior-dev/MentorAgent/blob/main/TRADEMARKS.md).
