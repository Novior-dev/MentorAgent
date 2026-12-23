# The AutoMentor: a guide

The AutoMentor lets MentorAgent find what your application can do without an attribute on each method or page: the
public methods of your services become **candidate actions**, and the pages of your application, with what each page
offers, become known. This guide is the path through it, for version 1.7.0: when to turn it on, what the code
decides and what a console decides, and how the graphical actions work in Blazor, React and Angular.

The reference, option by option, is the README of Novior.MentorAgent; the rules, one by one, are in
[ACTION-RULES.md](ACTION-RULES.md). This guide does not repeat them: each chapter says where to read on.

- [Part 1 — Turning the AutoMentor on](#part-1--turning-the-automentor-on)
- [Part 2 — Graphical actions in Blazor, React and Angular](#part-2--graphical-actions-in-blazor-react-and-angular)

## Part 1 — Turning the AutoMentor on

### What it is

Without the AutoMentor, the model is offered only what your code declares: methods with `[MentorAction]`, pages with
`[MentorPage]`, UI actions a page registers. With it:

- the public methods of your services, inside a perimeter of namespaces you name, become **candidates**: actions that
  start **off** and **ask for a confirmation**, so no model is offered one until a governor turns it on;
- the pages of your application are listed from its routes, with what a scan or the users' browsers saw on them;
- with `NavigateToRoutes`, from 1.7.0, the model may also navigate to the pages read from the routes.

The AutoMentor is off by default. Turning it on offers the model no new action by itself: a candidate stays off
until someone outside the code turns it on.

### Turning it on in code

```csharp
builder.Services.AddMentorAgent(options =>
{
    options.AutoMentor.Enabled = true;
    options.AutoMentor.Namespaces = ["Shop.Services"];   // the perimeter: Shop.Services and the namespaces under it
});
builder.Services.AddScoped<ExpenseService>();             // a candidate runs on the instance the container gives
```

- **The perimeter.** Only the namespaces in `AutoMentor.Namespaces`, and those under them. With no namespace there is
  no candidate, and the log says so. Nothing outside the perimeter becomes an action, so nobody can turn it on.
- **What the model reads.** A candidate's description is the `<summary>` of the method's XML documentation comment:
  set `<GenerateDocumentationFile>true</GenerateDocumentationFile>` in the project of your services. Whoever writes
  the comment writes what the model reads about the action.
- **What stays out.** `[MentorExclude]` on a class or a method keeps it out of the candidates, and out of the trace.
  Use it for whatever must never become an action, whoever asks.
- **The roles** of a candidate are those of `[Authorize(Roles = …)]` on the method and its class; MentorAgent checks
  them before the call.

Read on: [Candidates from your services](https://github.com/Novior-dev/MentorAgent/blob/main/Novior.MentorAgent/README.md#candidates-from-your-services--automentor)
and the `candidate` rules of [ACTION-RULES.md](ACTION-RULES.md).

### What the code decides, and what a governor decides

An `IMentorActionGovernor`, registered once with `AddMentorActionGovernor<T>()`, decides from outside the code, for
example from an administration console, whether each action is on, the roles it requires, whether the user confirms
it, and the description the model reads.

- **Narrowing is always allowed.** A governor may turn an action off, add a confirmation or require other roles.
- **Widening is a power you hand over.** Registering a governor gives whoever implements it the power to widen what
  the code allows: turn on a candidate or an action shipped off, require no role, take a confirmation away. What
  may be widened, when, and with whose approval is the governor's to check.
- **A console that governs** should widen only when three conditions hold together: the application's code allows
  it, with a setting of the governor's own package that is off by default; whoever administers the application chose,
  for that application, that the console's word wins over the code's; and a second person approved the change. With
  the code winning, an approved proposal goes back to the developers as code instead of being applied.
- **Never outside the perimeter.** Whatever the governor answers, it cannot reach a method outside
  `AutoMentor.Namespaces`, one with `[MentorExclude]`, or MentorAgent's own tools.
- **A governor that fails stops the action.** A governor that throws or does not answer in time stops the action
  instead of going back to the code, which would undo what it narrowed.

Every decision of the gate (allowed, denied, confirmed, run, failed) reaches the `IMentorActionObserver`s you
register: the place for an audit trail of who turned what on. Some options may also change while the application
runs, and each one says which way is narrower (`MentorRuntimeOptions.ChangeableOptions`, from 1.7.0), so a console
can refuse a change that widens what the code set.

Read on: [Governing actions from outside the code](https://github.com/Novior-dev/MentorAgent/blob/main/Novior.MentorAgent/README.md#governing-actions-from-outside-the-code--imentoractiongovernor),
[Auditing the gate's decisions](https://github.com/Novior-dev/MentorAgent/blob/main/Novior.MentorAgent/README.md#auditing-the-gates-decisions--imentoractionobserver)
and [Changing options while the application runs](https://github.com/Novior-dev/MentorAgent/blob/main/Novior.MentorAgent/README.md#changing-options-while-the-application-runs).

### The pages

With `AutoMentor.Enabled`, MentorAgent knows the pages of your application in three ways:

1. **From the routes**, with no attribute: the components with `@page`, as the router reads them, and the pages a
   WebAssembly client or a front end sends.
2. **From a scan** in development or in CI, which writes `mentor-ui-manifest.json` with what each page offers: the
   build embeds it in the application (Part 2).
3. **From the users' browsers** in production (`ObservePages`), for the pages no scan read (Part 2).

`IMentorActionCatalog.GetPages()` lists them, each with its coverage: `ToScan`, `Scanned` or `Observed`.

By default the model navigates only to the pages with `[MentorPage]`. With `NavigateToRoutes`, from 1.7.0, a session
also offers it the pages read from the routes that its user may open:

```csharp
builder.Services.AddMentorAgent(options =>
{
    options.AutoMentor.Enabled = true;
    options.AutoMentor.NavigateToRoutes = true;
    options.AutoMentor.NavigationExclude = ["/Account", "/Admin"];   // replaces the default, /Account
});
```

Leave out the pages the model should not open, such as administration or static pages, with `NavigationExclude`.
Each page offered costs about ten input tokens per request, up to `NavigationLimit` pages (40 by default).

Read on: [Pages from your routes](https://github.com/Novior-dev/MentorAgent/blob/main/Novior.MentorAgent/README.md#pages-from-your-routes--automentor)
and [Navigating to them](https://github.com/Novior-dev/MentorAgent/blob/main/Novior.MentorAgent/README.md#navigating-to-them--navigatetoroutes).

### Data and consent

- **The library sends nothing to a console.** A governor, and what it sends, is the code of its own package: read
  what it sends before you register it. For the Novior bridge it is in [PRIVACY.md](PRIVACY.md), "With the Novior
  bridge".
- **The observation is data you collect.** In production the widget sends the structure of the pages your users open
  and the labels of their elements, never a value: tell your users, or turn it off with
  `AutoMentor.ObservePages = false`. A label is text of the page and may name a record: keep record data out of
  labels you control, and out of `data-mentor-id`.
- **The scan clicks.** A scan runs your application's code with its own user: run it on development data only.

### Before production: a check list

- `AutoMentor.Namespaces` names only the services you mean; `[MentorExclude]` covers what must never be an action.
- The project of your services writes its XML documentation file, and its comments are fit for a model to read.
- A governor, if you register one, narrows by default, and widens only with the approvals you decided.
- An `IMentorActionObserver` keeps the audit trail you need.
- With `NavigateToRoutes`, `NavigationExclude` covers the pages the model must not open.
- The observation is either told to your users or off.
- The manifest is scanned from development data and committed with the code.

## Part 2 — Graphical actions in Blazor, React and Angular

A graphical action is something the model does on a page: navigate to it, run one of its UI actions, or run a
**recipe**, a sequence of steps on one page (write a field, choose an option, click) approved outside the code and
run in the user's browser. To offer them, MentorAgent needs to know what each page has.

### Where the pages' elements come from

| Source | When | What it reads |
|---|---|---|
| The scan, `Novior.MentorAgent.Scanner` | In development, in the background, in `Development` only | Each page, with no user and then with each role of `Roles` |
| The scan in CI, `novior-mentor scan` | In a pipeline, against a test environment | The same, with the accounts the pipeline gives |
| The observation, `ObservePages` | In production, in the users' browsers | What the users open, counted once two users saw it the same |

The scan is the main way to give the AutoMentor its pages; the observation adds what the scan did not open.

```xml
<PackageReference Include="Novior.MentorAgent.Scanner" Version="1.9.0" Condition="'$(Configuration)' == 'Debug'" />
```

```csharp
builder.Services.AddMentorAgent(options => options.AutoMentor.Enabled = true);
#if DEBUG
builder.Services.AddMentorUiScanner(options => options.Roles = ["Manager"]);
#endif
```

In CI, the .NET tool runs the same scan from outside the application, and fails the pipeline when the committed
manifest is out of date:

```bash
dotnet tool install --global Novior.MentorAgent.Cli
novior-mentor scan --url https://test.example.com --project src/Shop/Shop.csproj \
    --account Manager=SCAN_MANAGER_COOKIE --fail-on-change
```

`SCAN_MANAGER_COOKIE` is a secret of the pipeline: the session cookie of a test account with that role alone.

### Blazor

- **Blazor Server and Auto.** Register the scanner in the host; the pages of an Auto application's client project are
  scanned with the others. The observation runs in the circuit.
- **Blazor WebAssembly.** The client of Novior.MentorAgent.Blazor sends its pages to the server at every connection.
  A standalone app has no host to scan from: run `novior-mentor scan` against its development server, and put the
  manifest in the project of the server. The observation reaches the server through the hub.
- **.NET MAUI Blazor Hybrid.** Start the scan on the app's services with `StartMentorUiScan()`, in a Debug build, on
  Windows: it reads each page in the app's own window, with the app's own user.
- **Recipes** run in the widget, by themselves.

### React and Angular (from 1.7.0)

- **The scan.** Give the scanner `FrontEndUrl`, the address of the front end's development server (Vite, Angular
  CLI), and `FrontEndRoutes`, its routes as its router writes them; without routes it follows the links from the
  first page. It reads the front end with no user, since its user signs in to the host only.
- **The routes, the recipes and the observation** come with `/mentor/agent.js`, a module the server serves, tied to
  the front end's own SignalR connection: no npm package. `attach` sends the routes, Angular's `Routes` or React
  Router's route objects included, runs the recipes, and observes the page.

```js
import { attach, path } from 'https://api.example.com/mentor/agent.js?v=1.9.0';
const mentor = attach(connection, { accessToken: () => token(), routes: ['/orders', '/orders/:id'] });
await connection.invoke('UpdatePageContext', { pageName: 'Orders', contextData: {}, uiActions: [], path: path() });
```

- **The page's path.** The hub offers the recipes of the page whose `path` the page context carries: a front end that
  sends none is offered none.
- **The fields.** A recipe writes a field as typing would, so React's controlled fields and Angular's forms keep the
  value.
- **The outcome of a UI action.** A client that sets `answersUIActions` in its page context answers each UI action
  with `POST /mentor/ui-action-result`, and the model learns whether the page ran it. A client that does not set it
  gets the action as fire-and-forget, and it counts as done once it is sent.

Read on: the Novior.MentorAgent.Server README, [Recipes in React, Angular and other front ends](https://github.com/Novior-dev/MentorAgent/blob/main/Novior.MentorAgent.Server/README.md#recipes-in-react-angular-and-other-front-ends).

### What is read well, and what depends on the page

| Level | Elements |
|---|---|
| **Read fully** | Interactive elements with a role and a label: an `aria-label`, a label tied to the field, or the visible text of a button, a link, a tab or a menu item. A field with an id of its own and a `<label for>` keeps its label. |
| **Read in part** | What repeats (the rows of a table, a list of links, cards, a feed) is read once, as a pattern with no label; siblings that differ only by position, such as Save and Cancel, are read as one, unless each has a `data-mentor-id` of its own. The scan opens one level of clicks: a menu inside a menu stays out. |
| **Depends on ARIA** | An element inside a menu with neither `aria-expanded` nor `aria-haspopup` stays out of the manifest: it has no box on the page until someone opens the menu. A recipe chooses a combobox of a component library by its ARIA roles, `combobox` then `option`. |

Give stable selectors with `data-mentor-id` on the elements, or on a container of theirs, and never put record data
in it.

### The protections

- **Never a value.** A password field, card data (`autocomplete="cc-*"`), a hidden or disabled element and anything
  inside `data-mentor-exclude` never reach the manifest or the observation, and the manifest's format has no place
  for a value.
- **The manifest is read as untrusted.** An element of another shape is left out, and a manifest of another version
  leaves every page to scan.
- **Labels only once two users saw them**, in the observation, so one user's name in a menu never reaches the others.
- **The gate decides every action.** On the hub, a client receives a UI action only when the gate let it through
  (`page.gated`).
- **What a scan must not click** carries `data-mentor-scan="skip"`; and a scan, in development or in CI, runs on
  development or test data only.

Read on: [The scan of the pages](https://github.com/Novior-dev/MentorAgent/blob/main/Novior.MentorAgent/README.md#the-scan-of-the-pages--noviormentoragentscanner),
[What the users' browsers show](https://github.com/Novior-dev/MentorAgent/blob/main/Novior.MentorAgent/README.md#what-the-users-browsers-show--observepages)
and the `page` rules of [ACTION-RULES.md](ACTION-RULES.md).
