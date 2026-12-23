using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Novior.MentorAgent.Declarative;

/// <summary>
/// BUG-320 — reads YAML into YamlDotNet's nodes after a look at its shape, so that no definition can end the process or
/// keep it busy without end. What reads a definition goes down into its nodes, and through each alias into the node it
/// names:
/// <list type="bullet">
///   <item>an alias inside its own anchor (<c>&amp;a [*a]</c>) is a node that holds itself: as a mapping's key it overflowed
///   the stack in YamlDotNet before 18.1.2 (GHSA-r5w3-c3gf-w53h), which no <c>catch</c> stops, and a walk of the nodes
///   ends in an error that says nothing of the text;</item>
///   <item>a few lines of aliases to lists of aliases are billions of nodes;</item>
///   <item>nodes thousands deep overflow the stack, of YamlDotNet and of the Agent Framework's reader.</item>
/// </list>
/// All are refused with their place, from the parser's events, before any node is made. Any other alias, to a node
/// written before it, is read as before.
/// </summary>
internal static class SafeYaml
{
    /// <summary>The nodes the aliases of one text may stand for, together: far above what a definition needs.</summary>
    internal const int MaxRepeatedNodes = 10_000;

    /// <summary>How deep lists and mappings may be nested: a definition needs a handful.</summary>
    internal const int MaxDepth = 100;

    /// <summary>The nodes under an anchor, its aliases followed; null while the node is still being read.</summary>
    private sealed class Anchored { public long? Nodes; }

    /// <summary>The documents of <paramref name="yaml"/>; <see cref="YamlException"/> when it is not YAML, or <see cref="Check"/> refuses it.</summary>
    internal static YamlStream Load(string yaml)
    {
        Check(yaml);
        var stream = new YamlStream();
        var parser = new Parser(new StringReader(yaml));
        try
        {
            stream.Load(parser);
        }
        catch (InvalidOperationException ex)
        {
            // BUG-321: the scanner's own error for some texts that are not YAML, such as a list left open before a key.
            var at = parser.Current?.End ?? Mark.Empty;
            throw new YamlException(at, at, "the text after this place is not valid YAML", ex);
        }
        return stream;
    }

    /// <summary>
    /// Refuses, with <see cref="RefusedYamlException"/>, an alias inside its own anchor, one written before its anchor
    /// (which could close such a circle), aliases that stand for more than <see cref="MaxRepeatedNodes"/> nodes, and
    /// lists and mappings nested more than <see cref="MaxDepth"/> deep. A text the parser refuses is not refused here for
    /// that, nor is an alias without an anchor: the reading says those.
    /// </summary>
    internal static void Check(string yaml)
    {
        var parser = new Parser(new StringReader(yaml));
        var anchors = new Dictionary<AnchorName, Anchored>();
        var early = new Dictionary<AnchorName, Mark>();
        var open = new Stack<(Anchored Node, long Before)>();
        long nodes = 0, repeated = 0;

        Anchored Start(NodeEvent node)
        {
            var anchored = new Anchored();
            if (node.Anchor.IsEmpty) return anchored;
            if (early.TryGetValue(node.Anchor, out var alias))
                throw new RefusedYamlException(alias, $"the alias *{node.Anchor} comes before its anchor");
            anchors[node.Anchor] = anchored;   // written again, the name is the new node's from here
            return anchored;
        }

        while (Next(parser, yaml))
        {
            switch (parser.Current)
            {
                case DocumentStart:
                    anchors.Clear();
                    early.Clear();
                    break;
                case AnchorAlias alias when !anchors.ContainsKey(alias.Value):
                    nodes++;
                    early.TryAdd(alias.Value, alias.Start);
                    break;
                case AnchorAlias alias:
                    if (anchors[alias.Value].Nodes is not { } size)
                        throw new RefusedYamlException(alias.Start, $"the alias *{alias.Value} is inside its own anchor, a node that would hold itself");
                    nodes += size;
                    repeated += size;
                    if (repeated > MaxRepeatedNodes)
                        throw new RefusedYamlException(alias.Start, $"the aliases up to here stand for more than {MaxRepeatedNodes} nodes");
                    break;
                case Scalar scalar:
                    Start(scalar).Nodes = 1;
                    nodes++;
                    break;
                case NodeEvent collection:
                    open.Push((Start(collection), nodes));
                    nodes++;
                    if (open.Count > MaxDepth) throw TooDeep(collection.Start);
                    break;
                case SequenceEnd or MappingEnd:
                    var (node, before) = open.Pop();
                    node.Nodes = nodes - before;
                    break;
            }
        }
    }

    private static bool Next(Parser parser, string yaml)
    {
        try
        {
            return parser.MoveNext();
        }
        catch (Exception ex) when (ex is YamlException or InvalidOperationException)
        {
            // YamlDotNet's reading stops at the same place, and says it. The Agent Framework's reader may take the text all
            // the same, and goes down by its indentation: what the parser did not reach is looked at by that.
            CheckIndentation(yaml);
            return false;
        }
    }

    private static void CheckIndentation(string yaml)
    {
        var levels = new Stack<int>();
        var number = 0;
        foreach (var line in yaml.AsSpan().EnumerateLines())
        {
            number++;
            var indent = line.IndexOfAnyExcept(' ', '\t');
            if (indent < 0) continue;
            while (levels.TryPeek(out var outer) && outer >= indent) levels.Pop();
            levels.Push(indent);
            if (levels.Count > MaxDepth) throw TooDeep(new Mark(0, number, indent + 1));
        }
    }

    private static RefusedYamlException TooDeep(Mark at) => new(at, $"lists and mappings nested more than {MaxDepth} deep");
}

/// <summary>A shape a definition may not have: <see cref="YamlException.Start"/> says where, the message what.</summary>
internal sealed class RefusedYamlException(Mark at, string fault) : YamlException(at, at, fault);
