# Security and privacy by design

What MentorAgent keeps, where it keeps it, what leaves your application and to whom, and what it sends to nobody.
It is written for whoever evaluates the library before adopting it. Each statement names the test or the action
rule that proves it; a statement no test proves is marked **limit**, and says so.

This document describes what the library does. It does not claim conformity with any standard or regulation:
what your application does with the data is yours to assess.

## What stays in your application

| Data | Where it stays | Proof |
|---|---|---|
| **The conversation** | In memory, in the agent's session, inside the scope of the circuit or of the hub connection. It goes when the scope closes: the disconnection, the end of the circuit, *New conversation*, a restart. `MaxSessionMessages` shortens it. With a `ChatHistoryProvider` of yours it stays where you keep it. | **limit**: no test proves that the history goes when the scope closes |
| **The memory** | Off by default (`UseMemoryContext = false`). On, each fact is the user's key, its name, its text and its time, in the process's memory with the default store; a store of yours decides where. Embeddings are computed for ranking and never saved. `forget_all` removes all the user's facts, and is not offered to a task from another agent (BUG-311). | `Forget_all_clears_only_the_current_user`, `Forget_all_clears_only_the_signed_in_caller`, `The_forget_all_tool_clears_the_store`, `A_task_from_another_agent_is_not_offered_forget_all_and_a_greeting_keeps_the_callers_memory`. **limit**: with a store of yours, `ClearAsync` does what you wrote |
| **The usage metrics** | Totals only: turns, calls and tokens per model, estimated costs, the most called actions by name, errors and blocks; the same per tenant. No figure per user. In memory, saved only if you register an `IMentorMetricsStore`. `GET /mentor/admin/metrics` asks for `DashboardRole`. | **limit**: no test states "no figure per user"; the counters have no user key |
| **What the users' browsers show** (`ObservePages`) | Structure only, never a value (`page.observe-values`). An element waits in memory until two different users saw it the same: from 1.6.0 the library keeps a fingerprint of its label, not the label; an element that waited 24 hours with no second user waits again from the start, and each user or connection holds at most 500 waiting, within 10,000 (BUG-290, BUG-291). `GetPages()` gives no label. The log has no path and no text of the page. | `page.observe-private`, `page.observe-values`, `No_text_of_the_page_is_kept_only_the_fingerprints_that_tell_two_users_apart`, `PageRoutesTests` |
| **Images the user attaches** | Only with `EnableImageInput = true` (off by default), png, jpeg, gif or webp, 4 MB and 4 a message. They go to the model as they are and stay in the conversation (above); the library never writes them to disk. | **limit**: no test proves they are not written to disk |
| **The rate limit's counters** | Only with `RateLimitPerUser` above 0 (off by default). In memory, keyed by the user's id, or for an MCP caller with no id by `ip:<address>`. From 1.6.0 an entry leaves memory soon after its window (`RateLimitWindowSecs`) is past, however quiet the application (BUG-294). | `McpCallGatesTests`, `An_id_or_an_address_leaves_memory_soon_after_its_window_however_quiet_the_application` |

## What goes to the model's provider

With every request of a turn, besides the messages, the tools' definitions and their results:

- the name of the page and the data your page puts in its context (`ContextData`);
- the **name and the roles of the signed-in user**, when there is an `AuthenticationStateProvider`
  (`UserRolesContextTests`);
- the **current URL**, query included, where there is a `NavigationManager`;
- the server's **date and time**;
- the memory's facts, with `UseMemoryContext`; the documents RAG found, with a source; the images attached, with
  `EnableImageInput`.

The classifier (`ClassifierChatClient`, which may be another provider) reads the user's words alone, without the
context block, for routing, the scope check, the check of announced actions and, with memory on, the extraction of
facts (`The_request_classifier_and_the_router_read_the_users_words_alone`).

An image given as a URL is downloaded by the provider, and hosted tools (web search, code interpreter) run at the
provider. With `UseServiceManagedHistory` the provider keeps the conversation, and the library never deletes it
there: its retention is the provider's terms.

**Limit:** the user's name, the roles, the URL and the time cannot be turned off by an option.
`SessionContextPlacement` decides only where they go, in the instructions or in the last message.

## What leaves as telemetry

**Nothing, by default.** With `EnableObservability = false` the library registers no `ActivitySource` and no
`Meter`, and adds no `UseOpenTelemetry()` to the model's client
(`SensitiveDataTests.Observability_itself_is_off_by_default_too` checks the default;
**limit**: no test listens to the source with the option off).

Turned on, MentorAgent's own spans and counters carry the tool's name, the outcome, the reason code, the
confirmation, the surface, the agent and the purpose of a model call, the RAG source's type, an exception's type
(never its message), and the tenant's id when the application resolves tenants. **No user** (neither name nor id),
no session or turn id, no page path (`The_span_of_each_call_names_the_agent_and_the_purpose_and_never_the_user`,
`The_tool_span_carries_the_outcome_and_the_confirmation`, `ToolFailureTests`). A tenant's id is personal data
where a tenant is a person: then it is in the metrics.

The text of the conversation stays out unless you set `ObservabilityIncludeSensitiveData`, which is for
development only (`With_the_flag_off_the_users_own_words_never_reach_a_span`,
`Turning_it_on_is_what_puts_the_content_in`). **Limit:** that the arguments and results of a tool stay out of
Microsoft.Extensions.AI's spans rests on its `EnableSensitiveData = false`; our test has no tool call.

## Logs

- **The user** appears at Information and Warning only as `caller#` and ten hexadecimal characters of a SHA-256 of
  the id; the MCP audit line, one per `tools/call`, uses the same and never writes arguments or results
  (`Every_call_leaves_one_audit_line_without_the_callers_identity_in_clear`). It is a pseudonym, not anonymous
  data: it has no secret key, so whoever knows the id can compute it.
- **An action that fails** logs the exception's type, never its message; so does a policy's or a governor's message
  (`ToolFailureTests`, `ActionPolicyTests`, `ActionGovernorTests`).
- **Failures of the infrastructure** (building the coordinator, an MCP server, an A2A peer, a RAG source, the
  classifier, the metrics store, the tour, the declarative files) log the whole exception, message included, at
  Warning or Error: a provider's message may carry what the provider puts in it.
- **At Debug**, the memory names the user with the same pseudonym and the fact by its name only, never what it says
  (from 1.6.0, BUG-293: `The_log_of_the_memory_names_the_fact_never_what_it_says_nor_the_users_id`); the code
  interpreter's output is logged shortened. **Limit:** no test reviews every log line at every level.

## Pseudonyms

| Who | How | Proof |
|---|---|---|
| A visitor who has not signed in | `anonymous:` and a random GUID per circuit or connection (`AnonymousIdentity.PerSession`, the default); `Shared` puts every visitor on `anonymous` | `AnonymousIsolationTests` |
| A user, in the observation of the pages | An HMAC-SHA256 of the authentication type and the id, with a random 32-byte key made at every start of the process, 64 bits kept; a visitor who has not signed in is a random 64-bit number per connection | `Two_connections_of_one_signed_in_user_are_one_user`, `page.observe-shared` |
| A user, in the logs | `caller#` and a SHA-256 of the id, without a secret key (above) | `Every_call_leaves_one_audit_line_without_the_callers_identity_in_clear` |

The memory and the rate limit use the user's id as it is, in memory, with the tenant before it when there are
tenants.

## In the browser

The widget keeps three keys in `localStorage`: `mentoragent.tour.seen`, `mentoragent.tour.step` and
`mentoragent.voice.output`. No `sessionStorage`, no cookie, no IndexedDB, and the conversation is never saved in
the browser; if the browser refuses storage, the widget goes on without it. **Limit:** no test lists the keys.

## What the library sends to nobody

MentorAgent opens no connection of its own: no statistics, no version check, no CDN. It connects only to what the
application configures: the chat model, the classifier and the embedding generator it gives, the MCP servers it
consumes, the A2A peers, the feed of an `IMentorAgentSource`, and, in WebAssembly, the tour on the application's
own origin. `Novior.MentorAgent.Scanner`, in development only, drives a local browser on localhost.
**Limit:** no test measures the connections; the proof is the code and the list of dependencies.

## With the Novior bridge

The bridge (`Novior.MentorAgent.Bridge`, a separate package) is not part of the library: an application adds it
to be governed by the Novior console. What it sends is decided and tested in the bridge, and its README, "The
events", is the reference. In short:

- **Never the text.** It never sends the conversation, a confirmation request or banner, or the text of an
  error. Every document it sends is checked against the fields of its contract: what the contract does not name
  does not leave.
- **What it sends:** the events of the actions and of the confirmations, the gate's decisions (outcome, reason,
  agent, no arguments), counts and state (a per-minute summary of the model calls, a heartbeat, failed hooks),
  and the inventory: the actions' names, descriptions and argument schemas, the page labels of the UI actions
  and, for an application with the AutoMentor, its pages with their route and interactive elements, never a value
  (the labels of a select's options only with `SendPageOptions`, off by default), and the names of its agents,
  teams, recipes and models. An action's arguments are off by default; only the application can turn them on,
  never the console, and the fields of the conversation's text are left out even then. A conversation text under
  another field name is not recognized.
  A page's label leaves as the application names it: the bridge cannot tell a label from personal data, so name
  the pages without identifiers or personal data (not `/orders/123/mario`).
- **Diagnostics the console turns on.** For one application and until a set time, the console can ask for one
  event per model call: the logical model name, the tokens, the outcome and the duration. Never a text, the
  message of an error, the user, the session, the action or the arguments; it turns itself off at that time.
- **The local switch.** When someone switches the AI off or on with `novior-bridge` on the machine, the console
  receives the command with the system user, the machine name and the reason that person typed, in clear:
  personal data of the operator, not of the users of the application.
- **The user**, by default, is a pseudonym: `u-` and an HMAC-SHA256 of the user's id, cut to 96 bits, with a key
  derived (HKDF) from the application's key. It is still personal data under the GDPR: whoever has the
  application's key and a list of ids can find the person. It changes when the application's key is renewed.
  With several tenants in one instance the tenant goes into the HMAC and never leaves. The application can choose
  `Plain` (the user's name, or the user's id when there is no name) or `None` (no user).
- **The session and the turn** are `s-` and `t-` pseudonyms, with a random key of the process that is never
  saved: after a restart the same session has another pseudonym.
- **Towards the application's own monitoring**, the meter `Novior.MentorAgent.Bridge` has six numbers on the
  bridge's state, with no text and no user id.
- **To whom.** Only the console of the application's connection string, over HTTPS.
- **What stays on the machine.** In the data folder: the last signed configuration, the state of the bridge, the
  spending of the budget period, the names of the actions observed outside the inventory, and the queue of the
  events not yet accepted by the console (at most 50,000 events and 32 MB). The queue holds the same events that
  will leave, so the arguments or a user in clear are there only if the application turned them on. Nothing of
  the conversations, never the key. There is no time limit: each file is overwritten, and the queue empties as
  the console accepts it. Without a data folder everything stays in memory.
