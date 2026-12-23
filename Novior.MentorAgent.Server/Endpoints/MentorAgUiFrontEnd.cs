using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Novior.MentorAgent.Core;

namespace Novior.MentorAgent.Server.Endpoints;

/// <summary>
/// Story 1790 — the actions a front end declares in a run's <c>tools</c> (CopilotKit's <c>useCopilotAction</c>, for one),
/// as the UI actions of the thread's page. Read only with <see cref="MentorAgUiOptions.FrontEndActions"/>.
///
/// <para>
/// <b>The page.</b> The one the run names in <c>forwardedProps.pageName</c> — CopilotKit's <c>properties</c> — when the
/// name has the shape of a page's name (page.name-shape), else <see cref="MentorAgUiOptions.PageName"/>. The run's tools
/// are its actions, in place of those of the run before: <c>IMentorActionCatalog.GetRegistrations()</c> lists them as
/// <c>page:&lt;name&gt;</c>, and the turn offers each one only when the policies offer it, asked with the page's name, the
/// <c>AgUi</c> surface and the UI kind, as a UI action of a page on the hub is (page.offered).
/// </para>
///
/// <para>
/// <b>What is read of a tool, and its limits.</b> Its <c>name</c>, its <c>description</c> and its <c>parameters</c>, all
/// three the client's text that the model reads, and nothing else. A tool outside these limits is not an action: the
/// catalogue lists it as rejected, with its rule, and the log says so once, without its text.
/// <list type="bullet">
///   <item>page.name-shape — the name is not 1 to 64 characters of <c>[A-Za-z0-9_-]</c>, or there is none.</item>
///   <item>agui.tool-name-taken — an earlier tool of the run has the name, in any case; and, when the turn offers its
///   tools, a tool the turn already offers (<c>UIActionTools</c>).</item>
///   <item>agui.tool-limit — the run already has <see cref="MaxTools"/> actions.</item>
///   <item>agui.tool-description — the description is not text, is longer than <see cref="MaxDescriptionLength"/>
///   characters, or has a control or format character other than a tab or a line break.</item>
///   <item>agui.tool-schema — the parameters are not a JSON schema object, are longer than <see cref="MaxSchemaBytes"/>
///   bytes, name a property with another shape than a tool's name, or make a hint longer than
///   <see cref="MaxHintLength"/> characters.</item>
/// </list>
/// The schema reaches the model as the action's parameter hint, as a page's on the hub does: the types, the properties and
/// which of them are optional (<c>{ orderId: string, note: string? }</c>), never their descriptions.
/// </para>
///
/// <para>
/// <b>Running one</b> (slice 2). An action the gate lets through runs in the client: the run gets <c>TOOL_CALL_START</c>,
/// <c>TOOL_CALL_ARGS</c> and <c>TOOL_CALL_END</c>, with an id of the server's, then ends, and the turn waits for the run
/// that carries the tool's message with that id (<see cref="MentorAgUiTurn.CallAsync"/>). The arguments are an object of
/// the tool's parameters (<see cref="ArgumentsOf"/>). Of the result only whether it carries an <c>error</c> is read: its
/// content is the client's, and the model reads that the action ran, or that it failed (<see cref="ClientError"/>).
/// </para>
/// </summary>
internal static class MentorAgUiFrontEnd
{
    /// <summary>The most tools of one run that become actions.</summary>
    internal const int MaxTools = 64;

    /// <summary>The longest description of a tool, in characters.</summary>
    internal const int MaxDescriptionLength = 1024;

    /// <summary>The longest schema of a tool's parameters, in bytes of JSON.</summary>
    internal const int MaxSchemaBytes = 16 * 1024;

    /// <summary>The longest parameter hint the model reads for a tool, in characters.</summary>
    internal const int MaxHintLength = 512;

    /// <summary>The most values of an enumeration a hint lists.</summary>
    private const int MaxEnumValues = 16;

    /// <summary>The deepest nesting a hint shows; past it an object is <c>object</c>, an array <c>array</c>.</summary>
    private const int MaxHintDepth = 3;

    internal const string NameShape = "page.name-shape";
    internal const string ToolLimit = "agui.tool-limit";
    internal const string ToolDescription = "agui.tool-description";
    internal const string ToolSchema = "agui.tool-schema";

    /// <summary>
    /// The type a front end's action that failed in the client is recorded with, as <c>exceptionType</c>: the tool's
    /// message has an <c>error</c>, whose text is the client's and is never read.
    /// </summary>
    internal const string ClientError = "AgUiToolError";

    /// <summary>
    /// A tool of the run, as an action of its page; <paramref name="OnlyProperty"/> is the one property of its parameters,
    /// when they have exactly one.
    /// </summary>
    internal sealed record Tool(string Name, string Description, string? ParameterHint, string? OnlyProperty = null);

    /// <summary>A tool that is not an action, and the rule that left it out; no name when it has none to show.</summary>
    internal sealed record Rejection(string? Name, string Rule);

    /// <summary>The page of a run: its name, the tools that are its actions, and those left out.</summary>
    internal sealed record Page(string Name, IReadOnlyList<Tool> Tools, IReadOnlyList<Rejection> Rejected);

    /// <summary>
    /// Reads the run's page and its tools. Null, with the <paramref name="problem"/> of a 400, when <c>tools</c> is there
    /// and is not an array.
    /// </summary>
    internal static Page? Read(JsonElement root, MentorAgUiOptions options, out string? problem)
    {
        problem = null;
        var name = PageNameOf(root) ?? options.PageName;
        if (!root.TryGetProperty("tools", out var tools) || tools.ValueKind == JsonValueKind.Null)
            return new Page(name, [], []);
        if (tools.ValueKind != JsonValueKind.Array)
        {
            problem = "'tools' must be an array.";
            return null;
        }

        var accepted = new List<Tool>();
        var rejected = new List<Rejection>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in tools.EnumerateArray())
        {
            var rule = Take(entry, names, accepted.Count, out var tool, out var toolName);
            if (tool is not null)
            {
                accepted.Add(tool);
                names.Add(tool.Name);
            }
            else if (rejected.Count < MentorPageActionLimits.MaxRejectedPerPage)
                rejected.Add(new Rejection(toolName, rule!));
        }

        return new Page(name, accepted, rejected);
    }

    /// <summary>
    /// Makes the run's tools the actions of the thread's page, in place of those of the run before, and writes down in
    /// the trace of the pages the tools left out. Each action runs in the client through <paramref name="turn"/>.
    /// </summary>
    internal static void Show(IServiceProvider services, Page page, MentorAgUiTurn turn, ILogger logger)
    {
        var context = services.GetRequiredService<IMentorPageContext>();
        context.Clear();
        context.SetPageName(page.Name);
        foreach (var tool in page.Tools)
            context.RegisterUIActionAsync(tool.Name, tool.Description, parameter => turn.CallAsync(tool, parameter), tool.ParameterHint);

        if (context is not MentorPageContext shown) return;
        shown.ShownByFrontEnd();

        // Each rejection once: the client sends its tools again at every run.
        var rules = new SortedSet<string>(StringComparer.Ordinal);
        var written = 0;
        foreach (var rejection in page.Rejected)
            if (rejection.Name is { } name && shown.Reject(name, rejection.Rule))
            {
                written++;
                rules.Add(rejection.Rule);
            }

        if (written > 0)
            logger.LogWarning(
                "[MentorAgent:AG-UI] agui.tools-left-out: {Count} tool(s) of the front end are not actions of its page ({Rules}). IMentorActionCatalog.GetRegistrations() lists them as rejected, with their rule; each is written once.",
                written, string.Join(", ", rules));

        var nameless = page.Rejected.Count(r => r.Name is null);
        if (nameless > 0)
            logger.LogDebug("[MentorAgent:AG-UI] agui.tools-left-out: {Count} tool(s) of the front end have no name, and are not actions.", nameless);
    }

    /// <summary>
    /// The arguments of a call to <paramref name="tool"/>, as the JSON object the front end reads: the model's
    /// <c>parameter</c> when it is an object, also one the model wrote as a string of JSON; a single value as the tool's
    /// one property (<c>"7"</c> as <c>{"orderId":"7"}</c>), the shape a model often gives it; nothing as <c>{}</c>. Any
    /// other value is no argument the front end can read: the action fails with <see cref="ArgumentException"/>, and the
    /// model reads the hint of its parameters.
    /// </summary>
    internal static string ArgumentsOf(Tool tool, object? parameter)
    {
        var value = parameter switch
        {
            null => default,
            JsonElement element => element,
            _ => JsonSerializer.SerializeToElement(parameter),
        };
        if (value.ValueKind == JsonValueKind.String && ObjectIn(value.GetString()!) is { } written) value = written;

        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return "{}";
        if (value.ValueKind == JsonValueKind.Object) return value.GetRawText();
        if (tool.OnlyProperty is not { } property)
            throw new ArgumentException(
                $"'{tool.Name}' takes an object of its parameters" + (tool.ParameterHint is { } hint ? $": {hint}." : "."));

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName(property);
            value.WriteTo(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>The object a string of JSON holds, or null.</summary>
    private static JsonElement? ObjectIn(string text)
    {
        if (!text.AsSpan().TrimStart().StartsWith('{')) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The rule that leaves the tool out, or null with the tool as an action.</summary>
    private static string? Take(JsonElement entry, HashSet<string> names, int count, out Tool? tool, out string? name)
    {
        tool = null;
        name = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("name", out var value)
               && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

        if (name is null || !MentorPageActionTrace.IsActionName(name)) return NameShape;
        if (names.Contains(name)) return MentorPageContext.FrontEndNameTaken;
        if (count >= MaxTools) return ToolLimit;
        if (DescriptionOf(entry) is not { } description) return ToolDescription;
        if (!TryHint(entry, out var hint)) return ToolSchema;

        tool = new Tool(name, description, hint, OnlyPropertyOf(entry));
        return null;
    }

    /// <summary>The one property of the tool's parameters, when they have exactly one.</summary>
    private static string? OnlyPropertyOf(JsonElement tool)
    {
        if (!tool.TryGetProperty("parameters", out var schema) || schema.ValueKind != JsonValueKind.Object
            || !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return null;

        string? only = null;
        foreach (var property in properties.EnumerateObject())
        {
            if (only is not null) return null;
            only = property.Name;
        }
        return only;
    }

    /// <summary><c>forwardedProps.pageName</c>, when it has the shape of a page's name.</summary>
    private static string? PageNameOf(JsonElement root)
        => root.TryGetProperty("forwardedProps", out var props) && props.ValueKind == JsonValueKind.Object
           && props.TryGetProperty("pageName", out var value) && value.ValueKind == JsonValueKind.String
           && value.GetString() is { } name && MentorPageActionTrace.IsPageName(name)
            ? name
            : null;

    /// <summary>The tool's description: none is empty; null when it is not one the model may read.</summary>
    private static string? DescriptionOf(JsonElement tool)
    {
        if (!tool.TryGetProperty("description", out var value) || value.ValueKind == JsonValueKind.Null) return "";
        if (value.ValueKind != JsonValueKind.String) return null;

        var text = value.GetString()!;
        return text.Length <= MaxDescriptionLength && IsText(text) ? text : null;
    }

    /// <summary>
    /// No code point of Unicode category C but a tab and a line break: a description may have lines, never text the
    /// person reading the catalogue or the log cannot see (a bidirectional override, a zero-width character).
    /// </summary>
    private static bool IsText(string text)
    {
        for (var i = 0; i < text.Length;)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var used) != OperationStatus.Done) return false;
            if (rune.Value is not (0x09 or 0x0A or 0x0D)   // tab, line feed, carriage return
                && Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
                return false;
            i += used;
        }

        return true;
    }

    /// <summary>The parameter hint of the tool's schema: none without parameters; false for a schema left out.</summary>
    private static bool TryHint(JsonElement tool, out string? hint)
    {
        hint = null;
        if (!tool.TryGetProperty("parameters", out var schema) || schema.ValueKind == JsonValueKind.Null) return true;
        if (schema.ValueKind != JsonValueKind.Object || JsonMarshal.GetRawUtf8Value(schema).Length > MaxSchemaBytes) return false;

        // The whole shape, and when it is too long for a hint only its top level's.
        if (HintOf(schema, MaxHintDepth) is not { } full) return false;
        var text = full.Length <= MaxHintLength ? full : HintOf(schema, 1)!;
        if (text.Length > MaxHintLength) return false;

        hint = text == "object" ? null : text;   // an object with no property: no parameter
        return true;
    }

    private static string? HintOf(JsonElement schema, int maxDepth)
    {
        var text = new StringBuilder();
        return Write(schema, text, 0, maxDepth) ? text.ToString() : null;
    }

    private static bool Write(JsonElement schema, StringBuilder text, int depth, int maxDepth)
    {
        if (schema.ValueKind == JsonValueKind.True)
        {
            text.Append("any");   // JSON Schema's own "anything"
            return true;
        }

        if (schema.ValueKind != JsonValueKind.Object) return false;

        var type = schema.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        var hasProperties = schema.TryGetProperty("properties", out var properties);
        switch (type)
        {
            case "string":
                text.Append("string");
                if (EnumOf(schema) is { } values) text.Append(" (").Append(values).Append(')');
                return true;

            case "integer" or "number" or "boolean" or "null":
                text.Append(type);
                return true;

            case "array":
                if (depth >= maxDepth || !schema.TryGetProperty("items", out var items) || items.ValueKind == JsonValueKind.Null)
                {
                    text.Append("array");
                    return true;
                }

                text.Append("array<");
                if (!Write(items, text, depth + 1, maxDepth)) return false;
                text.Append('>');
                return true;

            case "object" or null when hasProperties:
                return WriteObject(schema, properties, text, depth, maxDepth);

            case "object":
                text.Append("object");
                return true;

            default:
                text.Append("any");
                return true;
        }
    }

    private static bool WriteObject(JsonElement schema, JsonElement properties, StringBuilder text, int depth, int maxDepth)
    {
        if (properties.ValueKind != JsonValueKind.Object) return false;
        if (depth >= maxDepth || !properties.EnumerateObject().Any())
        {
            text.Append("object");
            return true;
        }

        var required = RequiredOf(schema);
        text.Append("{ ");
        var first = true;
        foreach (var property in properties.EnumerateObject())
        {
            if (!MentorPageActionTrace.IsActionName(property.Name)) return false;
            if (!first) text.Append(", ");
            first = false;

            text.Append(property.Name).Append(": ");
            if (!Write(property.Value, text, depth + 1, maxDepth)) return false;
            if (!required.Contains(property.Name)) text.Append('?');
        }

        text.Append(" }");
        return true;
    }

    private static HashSet<string> RequiredOf(JsonElement schema)
    {
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var names) && names.ValueKind == JsonValueKind.Array)
            foreach (var name in names.EnumerateArray())
                if (name.ValueKind == JsonValueKind.String)
                    required.Add(name.GetString()!);
        return required;
    }

    /// <summary>The values of a string's enumeration, when each has the shape of a tool's name and they are few; else none.</summary>
    private static string? EnumOf(JsonElement schema)
    {
        if (!schema.TryGetProperty("enum", out var values) || values.ValueKind != JsonValueKind.Array) return null;

        var list = new List<string>();
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text
                || !MentorPageActionTrace.IsActionName(text) || list.Count == MaxEnumValues)
                return null;
            list.Add(text);
        }

        return list.Count > 0 ? string.Join('|', list) : null;
    }
}
