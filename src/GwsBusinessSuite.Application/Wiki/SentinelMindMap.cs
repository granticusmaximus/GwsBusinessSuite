using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GwsBusinessSuite.Application.Wiki;

// Mind map blocks (28-11-26, Grant: mind maps become Sentinel pages instead of a separate app). A
// `mindmap` block keeps its tree in props["doc"]: { "id", "topic", "children": [ ... ] }, the shape the
// old Mind Maps documents used, drawn and edited by wwwroot/js/sentinel-mindmap.js (jsMind). A page
// whose only block is a mind map fills the page, as a whiteboard does. Every save goes through
// NormalizeBlocksJson: the tree is re-serialized from known fields, checked against the limits, and
// the block's rich text is rebuilt from its topics, so search, tags, Ask and export read it.
public static class SentinelMindMap
{
    public const int MaxDocLength = 1_000_000;
    public const int MaxNodes = 2000;
    public const int MaxDepth = 40;
    public const int MaxTopicLength = 500;
    // Each level of a map is two levels of JSON (the topic's object and its children array); the
    // parser's default of 64 would refuse a map past about 30 levels before the depth check could
    // explain why. Room for MaxDepth, plus a little, so the check below gives the message.
    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = (MaxDepth + 4) * 2 };

    public static bool IsMindMapPage(IReadOnlyList<WikiBlock> blocks) =>
        blocks.Count == 1 && blocks[0].Type == WikiBlockTypes.MindMap;

    public static WikiBlock NewBlock(string topic = "Central idea") =>
        new(Guid.NewGuid(), WikiBlockTypes.MindMap, 0, [new WikiRichTextSpan(topic)],
            new Dictionary<string, string> { ["doc"] = NewDoc(topic) });

    public static string NewDoc(string topic) =>
        new JsonObject { ["id"] = "root", ["topic"] = topic, ["children"] = new JsonArray() }.ToJsonString();

    // Fast path: blocks JSON without a mind map block is returned as it is.
    public static string NormalizeBlocksJson(string blocksJson)
    {
        if (string.IsNullOrEmpty(blocksJson) || !blocksJson.Contains("\"mindmap\"", StringComparison.Ordinal)) return blocksJson;
        var blocks = WikiBlockJson.ParseBlocks(blocksJson);
        if (!blocks.Any(block => block.Type == WikiBlockTypes.MindMap)) return blocksJson;
        return WikiBlockJson.Serialize(blocks.Select(Normalize).ToList());
    }

    public static WikiBlock Normalize(WikiBlock block)
    {
        if (block.Type != WikiBlockTypes.MindMap) return block;
        var doc = NormalizeDoc(block.Props.GetValueOrDefault("doc"));
        var props = new Dictionary<string, string>(block.Props) { ["doc"] = doc };
        return block with { Props = props, RichText = RichText(doc) };
    }

    // Throws InvalidOperationException for a tree over the limits; a corrupt non-empty tree is refused
    // rather than saved as empty, so a bad client can't silently wipe someone's mind map.
    public static string NormalizeDoc(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return NewDoc("Central idea");
        if (json.Length > MaxDocLength) throw new InvalidOperationException("This mind map is too large to save (over 1 MB) - split it into several maps.");
        JsonNode? root;
        try { root = JsonNode.Parse(json, documentOptions: ParseOptions); }
        catch (JsonException) { throw new InvalidOperationException("The mind map couldn't be read, so it wasn't saved."); }
        if (root is not JsonObject rootObject) throw new InvalidOperationException("The mind map couldn't be read, so it wasn't saved.");

        var count = 0;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var clean = CleanNode(rootObject, 0, ref count, ids, isRoot: true);
        return clean.ToJsonString();
    }

    private static JsonObject CleanNode(JsonObject raw, int depth, ref int count, HashSet<string> ids, bool isRoot)
    {
        if (++count > MaxNodes) throw new InvalidOperationException($"A mind map can hold up to {MaxNodes} topics.");
        if (depth > MaxDepth) throw new InvalidOperationException($"A mind map can go up to {MaxDepth} levels deep.");
        var id = raw["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) && text.Length <= 64
            ? text.Trim()
            : isRoot ? "root" : Guid.NewGuid().ToString("N")[..12];
        if (!ids.Add(id)) id = Guid.NewGuid().ToString("N")[..12];
        var topic = raw["topic"] is JsonValue topicValue && topicValue.TryGetValue<string>(out var t) ? t.Trim() : string.Empty;
        if (topic.Length > MaxTopicLength) topic = topic[..MaxTopicLength];
        if (topic.Length == 0) topic = isRoot ? "Central idea" : "Topic";

        var node = new JsonObject { ["id"] = id, ["topic"] = topic };
        // Which side a top-level topic sits on, and whether a topic is folded: kept when valid.
        if (raw["direction"] is JsonValue d && d.TryGetValue<string>(out var direction) && direction is "left" or "right") node["direction"] = direction;
        if (raw["expanded"] is JsonValue e && e.TryGetValue<bool>(out var expanded) && !expanded) node["expanded"] = false;
        var children = new JsonArray();
        if (raw["children"] is JsonArray rawChildren)
        {
            foreach (var child in rawChildren.OfType<JsonObject>())
                children.Add(CleanNode(child, depth + 1, ref count, ids, isRoot: false));
        }
        node["children"] = children;
        return node;
    }

    // Every topic, one per line, root first: what search, tags and Ask read.
    public static IReadOnlyList<WikiRichTextSpan> RichText(string doc)
    {
        var spans = new List<WikiRichTextSpan>();
        foreach (var (topic, _) in Topics(doc))
        {
            if (spans.Count > 0) spans.Add(new WikiRichTextSpan("\n"));
            spans.Add(new WikiRichTextSpan(topic));
        }
        return spans;
    }

    // Depth-first (topic, depth) pairs; an unreadable doc reads as empty.
    public static IReadOnlyList<(string Topic, int Depth)> Topics(string? doc)
    {
        var topics = new List<(string, int)>();
        if (Parse(doc) is { } root) Walk(root, 0, topics);
        return topics;
    }

    private static void Walk(JsonObject node, int depth, List<(string, int)> topics)
    {
        if (topics.Count >= MaxNodes || depth > MaxDepth) return;
        topics.Add((TopicOf(node), depth));
        if (node["children"] is JsonArray children)
            foreach (var child in children.OfType<JsonObject>()) Walk(child, depth + 1, topics);
    }

    // Read-only views (a shared page, an export): the map as a nested outline, root as its heading.
    public static string ToHtml(string? doc)
    {
        if (Parse(doc) is not { } root) return "<div class=\"wiki-mindmap-outline\"></div>";
        var html = new StringBuilder("<div class=\"wiki-mindmap-outline\" role=\"group\" aria-label=\"Mind map\">");
        html.Append("<p class=\"wiki-mindmap-root\"><strong>").Append(WebUtility.HtmlEncode(TopicOf(root))).Append("</strong></p>");
        AppendChildren(root, html, 1);
        return html.Append("</div>").ToString();
    }

    private static void AppendChildren(JsonObject node, StringBuilder html, int depth)
    {
        if (depth > MaxDepth || node["children"] is not JsonArray children || children.Count == 0) return;
        html.Append("<ul>");
        foreach (var child in children.OfType<JsonObject>())
        {
            html.Append("<li>").Append(WebUtility.HtmlEncode(TopicOf(child)));
            AppendChildren(child, html, depth + 1);
            html.Append("</li>");
        }
        html.Append("</ul>");
    }

    private static JsonObject? Parse(string? doc)
    {
        if (string.IsNullOrWhiteSpace(doc)) return null;
        try { return JsonNode.Parse(doc, documentOptions: ParseOptions) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static string TopicOf(JsonObject node) =>
        node["topic"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    public static string ToMarkdown(string? doc)
    {
        var topics = Topics(doc);
        if (topics.Count == 0) return string.Empty;
        var markdown = new StringBuilder("**").Append(topics[0].Topic).Append("**\n");
        foreach (var (topic, depth) in topics.Skip(1))
            markdown.Append(new string(' ', (depth - 1) * 2)).Append("- ").Append(topic).Append('\n');
        return markdown.ToString();
    }
}
