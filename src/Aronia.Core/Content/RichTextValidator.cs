using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Problems;

namespace Aronia.Content;

/// <summary>
/// Validates rich text against the schema Aronia owns (schema version 1): ProseMirror-shaped JSON with the standard
/// ProseMirror/TipTap node and mark names. Unknown nodes, marks and attributes are rejected, and there is no raw
/// HTML node, so the stored format can't carry script.
/// </summary>
/// <remarks>
/// Internal links are references: their <c>ref</c> is normalised to <c>{ "id", "type" }</c> and reported to the caller,
/// which resolves the target and records it in the reference index. External links with safe schemes are allowed.
/// <c>component</c> nodes (embedded components, <c>{ "type": "component", "attrs": { "key", "componentType", "fields" } }</c>)
/// are allowed at the top level of a document whose field allows component types; the caller normalises each one.
/// </remarks>
public static class RichTextValidator
{
    private enum Group
    {
        Block,
        Inline,
    }

    private sealed record NodeRule(Group Group, string? Content, IReadOnlyDictionary<string, AttrRule> Attrs, bool AllowsMarks = false);

    private sealed record AttrRule(bool Required, Func<JsonNode?, bool> IsValid, string Expected);

    private static readonly IReadOnlyDictionary<string, AttrRule> NoAttrs = new Dictionary<string, AttrRule>();

    private static readonly AttrRule OptionalString = new(false, n => n is null || n.GetValueKind() == JsonValueKind.String, "a string or null");

    // Optional numeric attributes are omitted when unset, never null: the TS types (@aronia-cms/richtext) say
    // `start?: number`, and null would render as "null". The nullable ones are the string and list attributes
    // TipTap writes as null by default (heading id, code block language, cell colwidth). Shared fixtures in
    // tests/fixtures/richtext pin this for both the validator and the TS renderers.
    private static AttrRule Int(bool required, int min, int max) =>
        new(required, n => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && FieldValues.AsDouble(v) is var d && d == Math.Floor(d) && d >= min && d <= max,
            $"a whole number from {min} to {max}");

    private static readonly IReadOnlyDictionary<string, NodeRule> Nodes = new Dictionary<string, NodeRule>(StringComparer.Ordinal)
    {
        ["paragraph"] = new(Group.Block, "inline*", NoAttrs),
        ["heading"] = new(Group.Block, "inline*", new Dictionary<string, AttrRule> { ["level"] = Int(true, 1, 6), ["id"] = OptionalString }),
        ["bulletList"] = new(Group.Block, "listItem+", NoAttrs),
        ["orderedList"] = new(Group.Block, "listItem+", new Dictionary<string, AttrRule> { ["start"] = Int(false, 0, int.MaxValue) }),
        ["listItem"] = new(Group.Block, "block+", NoAttrs),
        ["blockquote"] = new(Group.Block, "block+", NoAttrs),
        ["codeBlock"] = new(Group.Block, "text*", new Dictionary<string, AttrRule> { ["language"] = OptionalString }),
        ["horizontalRule"] = new(Group.Block, null, NoAttrs),
        ["table"] = new(Group.Block, "tableRow+", NoAttrs),
        ["tableRow"] = new(Group.Block, "cell+", NoAttrs),
        ["tableHeader"] = new(Group.Block, "block+", CellAttrs()),
        ["tableCell"] = new(Group.Block, "block+", CellAttrs()),
        ["hardBreak"] = new(Group.Inline, null, NoAttrs),
        ["text"] = new(Group.Inline, null, NoAttrs, AllowsMarks: true),
    };

    private static readonly HashSet<string> TopLevelBlocks = ["paragraph", "heading", "bulletList", "orderedList", "blockquote", "codeBlock", "horizontalRule", "table"];

    private static readonly HashSet<string> SimpleMarks = ["bold", "italic", "underline", "strike", "code", "subscript", "superscript"];


    /// <summary>
    /// How deeply nodes nest, the document being level 1 and a text node the deepest (a list item in a list in the
    /// document holds its paragraph at level 4). Bounds the JSON depth of every document (well below System.Text.Json's
    /// default of 64 with any envelope around it) and the recursion of everything that walks one. Markdown input stays
    /// within it (<see cref="Markdown.MaxNesting"/>).
    /// </summary>
    public const int MaxDepth = 20;

    /// <summary>
    /// The most rich-text nodes one part (a variant, or the invariant part) holds across all its rich-text values unless
    /// the host sets another limit (<see cref="RichTextOptions.MaxNodes"/>, <c>Aronia:RichText:MaxNodes</c>; see
    /// <see cref="RichTextBudget"/>): the documents and every node in their <c>content</c> lists. Markdown input counts its
    /// output against what is left of it while it converts (<see cref="Markdown.DefaultMaxNodes"/>). A document validated
    /// without a budget holds at most this many.
    /// </summary>
    public const int DefaultMaxNodes = Markdown.DefaultMaxNodes;

    /// <summary>
    /// Walks the document without recursion, before anything is copied: the pointer to the first node deeper than
    /// <see cref="MaxDepth"/>, and its nodes (the walk stops once they pass <paramref name="maxNodes"/>).
    /// </summary>
    private static (string? Deep, long Nodes) Measure(JsonObject doc, string basePath, long maxNodes)
    {
        // Pointers are written only when a node is too deep: the walk again, in the same order, with them.
        var (deep, nodes) = Count(doc, maxNodes);
        return deep ? MeasureWithPointers(doc, basePath, maxNodes) : (null, nodes);
    }

    /// <summary><see cref="Measure"/> without pointers: whether a node is deeper than <see cref="MaxDepth"/>, and the nodes up to where the walk stopped.</summary>
    private static (bool Deep, long Nodes) Count(JsonObject doc, long maxNodes)
    {
        var pending = new Stack<(JsonObject Node, int Depth)>();
        pending.Push((doc, 1));
        long nodes = 1;
        while (pending.Count > 0)
        {
            var (node, depth) = pending.Pop();
            if (depth > MaxDepth)
            {
                return (true, nodes);
            }
            if (node["content"] is JsonArray content)
            {
                nodes += content.Count;
                if (nodes > maxNodes)
                {
                    return (false, nodes);
                }
                for (var i = content.Count - 1; i >= 0; i--)
                {
                    if (content[i] is JsonObject child)
                    {
                        pending.Push((child, depth + 1));
                    }
                }
            }
        }
        return (false, nodes);
    }

    private static (string? Deep, long Nodes) MeasureWithPointers(JsonObject doc, string basePath, long maxNodes)
    {
        var pending = new Stack<(JsonObject Node, string Path, int Depth)>();
        pending.Push((doc, basePath, 1));
        long nodes = 1;
        while (pending.Count > 0)
        {
            var (node, path, depth) = pending.Pop();
            if (depth > MaxDepth)
            {
                return (path, nodes);
            }
            if (node["content"] is JsonArray content)
            {
                nodes += content.Count;
                if (nodes > maxNodes)
                {
                    return (null, nodes);
                }
                for (var i = content.Count - 1; i >= 0; i--)
                {
                    if (content[i] is JsonObject child)
                    {
                        pending.Push((child, $"{path}/content/{i}", depth + 1));
                    }
                }
            }
        }
        return (null, nodes);
    }

    private static Dictionary<string, AttrRule> CellAttrs() => new()
    {
        ["colspan"] = Int(false, 1, 1000),
        ["rowspan"] = Int(false, 1, 1000),
        ["colwidth"] = new(false, n => n is null || (n is JsonArray a && a.All(x => x is JsonValue v && v.GetValueKind() == JsonValueKind.Number)), "a list of numbers or null"),
    };

    /// <summary>Validates a document and returns a copy of it.</summary>
    /// <exception cref="ProblemException"><c>validation</c>/<c>fieldInvalid</c> with a pointer to the first offending node.</exception>
    public static JsonNode Validate(string fieldKey, JsonNode value) => Validate(fieldKey, value, "/fields/" + fieldKey, null);

    /// <summary>
    /// Validates a document at <paramref name="basePath"/> (a JSON Pointer into the entry) and returns a normalised copy.
    /// Every internal link's <c>ref</c> object in the copy is passed to <paramref name="internalLink"/> with its pointer.
    /// </summary>
    public static JsonNode Validate(string fieldKey, JsonNode value, string basePath, Action<JsonObject, string>? internalLink) =>
        Validate(fieldKey, value, basePath, internalLink, null);

    /// <summary>
    /// <see cref="Validate(string, JsonNode, string, Action{JsonObject, string}?)"/>, where <paramref name="component"/>
    /// normalises each top-level <c>component</c> node (given the node and its pointer) and returns the node to store.
    /// Without it, component nodes are refused.
    /// </summary>
    public static JsonNode Validate(string fieldKey, JsonNode value, string basePath, Action<JsonObject, string>? internalLink, Func<JsonObject, string, JsonObject>? component) =>
        Validate(fieldKey, value, basePath, internalLink, component, new RichTextBudget(DefaultMaxNodes));

    /// <summary>
    /// <see cref="Validate(string, JsonNode, string, Action{JsonObject, string}?, Func{JsonObject, string, JsonObject}?)"/>
    /// against a part's node budget: the document's nodes are taken from <paramref name="budget"/> before any component
    /// node is normalised (so the rich text in its fields takes what is left), and a document of more nodes than are left
    /// is <c>fieldInvalid</c> at <paramref name="basePath"/>, found before the document is copied.
    /// </summary>
    public static JsonNode Validate(string fieldKey, JsonNode value, string basePath, Action<JsonObject, string>? internalLink, Func<JsonObject, string, JsonObject>? component,
        RichTextBudget budget) => Validate(fieldKey, value, basePath, internalLink, component, budget, copy: true);

    /// <summary>
    /// <see cref="Validate(string, JsonNode, string, Action{JsonObject, string}?, Func{JsonObject, string, JsonObject}?, RichTextBudget)"/>;
    /// without <paramref name="copy"/>, <paramref name="value"/> is the caller's to give (a document it just made, such as
    /// Markdown's conversion) and is normalised in place and returned rather than copied.
    /// </summary>
    internal static JsonNode Validate(string fieldKey, JsonNode value, string basePath, Action<JsonObject, string>? internalLink, Func<JsonObject, string, JsonObject>? component,
        RichTextBudget budget, bool copy, string? budgetPointer = null)
    {
        if (value is not JsonObject original)
        {
            throw Invalid(fieldKey, basePath, "must be a rich-text document: an object with \"type\": \"doc\"");
        }
        var (deep, nodes) = Measure(original, basePath, budget.Remaining);
        if (nodes > budget.Remaining)
        {
            throw budget.Exceeded(fieldKey, budgetPointer ?? basePath);
        }
        if (deep is not null)
        {
            throw Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
                $"'{fieldKey}' nests nodes deeper than {MaxDepth} levels.",
                "Flatten the document: fewer lists or quotes inside each other.",
                [new ProblemError(deep, "fieldInvalid", $"'{fieldKey}' nests nodes deeper than {MaxDepth} levels")]);
        }
        budget.Take(fieldKey, basePath, nodes);
        var doc = copy ? (JsonObject)original.DeepClone() : original;
        if (doc.ContainsKey("$markdown"))
        {
            throw Invalid(fieldKey, basePath, "takes Markdown only as { \"$markdown\": \"…\" } with nothing beside it; otherwise send the ProseMirror-shaped document");
        }
        if (doc.ContainsKey("$html"))
        {
            throw Invalid(fieldKey, basePath, "takes HTML only as { \"$html\": \"…\" } with nothing beside it; otherwise send the ProseMirror-shaped document");
        }
        if ((string?)doc["type"] != "doc")
        {
            throw Invalid(fieldKey, basePath + "/type", "must have \"type\": \"doc\" at the top");
        }
        var at = new Pointer(basePath);
        CheckKeys(fieldKey, at, doc, DocKeys);
        if (doc["attrs"] is not JsonObject attrs || attrs.Count != 1 || attrs["schemaVersion"] is not JsonValue version ||
            version.GetValueKind() != JsonValueKind.Number || FieldValues.AsDouble(version) != Aronia.RichText.SchemaVersion)
        {
            throw Invalid(fieldKey, basePath + "/attrs", $"must have \"attrs\": {{ \"schemaVersion\": {Aronia.RichText.SchemaVersion} }}");
        }
        if (doc["content"] is JsonArray blocks)
        {
            for (var i = 0; i < blocks.Count; i++)
            {
                if (blocks[i] is JsonObject node && (string?)node["type"] == "component")
                {
                    if (component is null)
                    {
                        throw Invalid(fieldKey, $"{basePath}/content/{i}", "can't contain embedded components: the field allows no component types");
                    }
                    blocks[i] = component(node, $"{basePath}/content/{i}");
                }
            }
        }
        CheckContent(fieldKey, at, doc, "block*", isDoc: true, internalLink);
        if (HasNul(doc) && FindNul(doc, basePath) is { } nulPath)
        {
            throw Invalid(fieldKey, nulPath, "can't contain the NUL character (U+0000)");
        }
        return doc;
    }

    /// <summary>The nodes that come with their parents, whatever a field allows.</summary>
    private static readonly HashSet<string> ImpliedNodes = ["text", "listItem", "tableRow", "tableHeader", "tableCell", "component"];

    /// <summary>
    /// Refuses nodes and marks a field doesn't allow (<c>[RichText(Allow = …)]</c>), with a pointer to the first one.
    /// Returns the document unchanged.
    /// </summary>
    public static JsonNode CheckAllowed(Schema.FieldSchema field, JsonNode doc, string basePath) =>
        FindDisallowed(field, doc, basePath) is { } found ? throw Invalid(field.Key, found.Path, found.Message) : doc;

    /// <summary>
    /// The first node or mark in a document that the field doesn't allow, with its pointer, or null: what
    /// <see cref="CheckAllowed"/> refuses in a write and <see cref="FieldValues.Check"/> in a publish. Component nodes aren't
    /// looked at: which types a field takes is <see cref="FieldValues.DisallowedComponent"/>'s.
    /// </summary>
    internal static (string Path, string Message)? FindDisallowed(Schema.FieldSchema field, JsonNode doc, string basePath)
    {
        if (field.Manifest.Allow is not { } allow || Allowed(doc))
        {
            return null;
        }
        // Something isn't allowed: the same walk with pointers finds it.
        return Walk(doc, basePath);

        bool AllowedNode(string type) => type == "doc" || ImpliedNodes.Contains(type) || allow.Nodes.Contains(type);

        bool Allowed(JsonNode? node)
        {
            if (node is not JsonObject obj)
            {
                return true;
            }
            if ((string?)obj["type"] is { } type && !AllowedNode(type))
            {
                return false;
            }
            if (obj["marks"] is JsonArray marks)
            {
                for (var i = 0; i < marks.Count; i++)
                {
                    if ((string?)marks[i]?["type"] is { } mark && !allow.Marks.Contains(mark))
                    {
                        return false;
                    }
                }
            }
            if (obj["content"] is JsonArray content)
            {
                for (var i = 0; i < content.Count; i++)
                {
                    if (!Allowed(content[i]))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        (string Path, string Message)? Walk(JsonNode? node, string path)
        {
            if (node is not JsonObject obj)
            {
                return null;
            }
            if ((string?)obj["type"] is { } type && !AllowedNode(type))
            {
                return (path, $"can't contain '{type}' nodes; the field allows {(allow.Nodes.Count == 0 ? "no block nodes" : string.Join(", ", allow.Nodes))}");
            }
            if (obj["marks"] is JsonArray marks)
            {
                for (var i = 0; i < marks.Count; i++)
                {
                    if ((string?)marks[i]?["type"] is { } mark && !allow.Marks.Contains(mark))
                    {
                        return ($"{path}/marks/{i}", $"can't contain '{mark}' marks; the field allows {(allow.Marks.Count == 0 ? "no marks" : string.Join(", ", allow.Marks))}");
                    }
                }
            }
            if (obj["content"] is JsonArray content)
            {
                for (var i = 0; i < content.Count; i++)
                {
                    if (Walk(content[i], $"{path}/content/{i}") is { } found)
                    {
                        return found;
                    }
                }
            }
            return null;
        }
    }

    /// <summary>Whether a string anywhere in <paramref name="node"/> holds U+0000 (<see cref="FindNul"/> then says where).</summary>
    private static bool HasNul(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                for (var i = 0; i < obj.Count; i++)
                {
                    if (HasNul(obj.GetAt(i).Value))
                    {
                        return true;
                    }
                }
                return false;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var item = array[i];
                    if (HasNul(item))
                    {
                        return true;
                    }
                }
                return false;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                return value.GetValue<string>().Contains('\0', StringComparison.Ordinal);
            default:
                return false;
        }
    }

    /// <summary>
    /// The pointer to the first string holding U+0000, which Postgres can't store in jsonb. It is written on the way back from it: a
    /// component's JSON can have names of any length around any number of values.
    /// </summary>
    private static string? FindNul(JsonNode? node, string path)
    {
        return Within(node) is { } below ? path + below : null;

        static string? Within(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj)
                    {
                        if (HasNul(value))
                        {
                            return $"/{key}{Within(value)}";
                        }
                    }
                    return null;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        if (HasNul(array[i]))
                        {
                            return $"/{i}{Within(array[i])}";
                        }
                    }
                    return null;
                default:
                    return HasNul(node) ? "" : null;
            }
        }
    }

    private static void CheckNode(string fieldKey, Pointer path, JsonNode? node, string expected, Action<JsonObject, string>? internalLink, bool topLevel = false)
    {
        if (node is not JsonObject obj || obj["type"] is not JsonValue typeValue || typeValue.GetValueKind() != JsonValueKind.String)
        {
            throw Invalid(fieldKey, path.ToString(), "must be a node object with a string \"type\"");
        }
        var type = typeValue.GetValue<string>();
        if (type == "component")
        {
            if (topLevel)
            {
                // Normalised by the caller before the document's content was checked.
                return;
            }
            throw Invalid(fieldKey, path.ToString(), "has an embedded component inside another node; components go at the top level of the document");
        }
        if (!Nodes.TryGetValue(type, out var rule))
        {
            throw Invalid(fieldKey, path.ToString(), $"contains the node type '{type}', which the rich-text schema doesn't allow");
        }

        var allowed = expected switch
        {
            "block" => TopLevelBlocks.Contains(type),
            "inline" => rule.Group == Group.Inline,
            "text" => type == "text",
            "listItem" => type == "listItem",
            "tableRow" => type == "tableRow",
            "cell" => type is "tableHeader" or "tableCell",
            _ => false,
        };
        if (!allowed)
        {
            throw Invalid(fieldKey, path.ToString(), $"has a '{type}' node where {Describe(expected)} is expected");
        }

        if (type == "text")
        {
            CheckKeys(fieldKey, path, obj, TextKeys);
            // Stega marks (07) brought along from the preview pane are dropped, never stored (the node is the copy's).
            if (obj["text"] is JsonValue marked && marked.GetValueKind() == JsonValueKind.String && marked.GetValue<string>() is var raw &&
                raw.Contains(Stega.Delimiter, StringComparison.Ordinal))
            {
                obj["text"] = Stega.Unmark(raw);
            }
            if (obj["text"] is not JsonValue text || text.GetValueKind() != JsonValueKind.String || text.GetValue<string>().Length == 0)
            {
                throw Invalid(fieldKey, path.With("/text"), "has a text node without text (text nodes must not be empty)");
            }
            CheckMarks(fieldKey, path, obj["marks"], allowMarks: expected != "text", internalLink);
            return;
        }

        CheckKeys(fieldKey, path, obj, rule.Content is null ? LeafKeys : DocKeys);
        CheckAttrs(fieldKey, path, type, obj["attrs"], rule.Attrs);
        if (rule.Content is not null)
        {
            CheckContent(fieldKey, path, obj, rule.Content, isDoc: false, internalLink);
        }
    }

    private static void CheckContent(string fieldKey, Pointer path, JsonObject node, string contentRule, bool isDoc, Action<JsonObject, string>? internalLink)
    {
        var expected = contentRule[^1] is '*' or '+' ? Expected(contentRule) : contentRule;
        var atLeastOne = contentRule.EndsWith('+');
        var content = node["content"];
        if (content is null)
        {
            if (atLeastOne)
            {
                throw Invalid(fieldKey, path.With("/content"), $"needs at least one {Describe(expected)}");
            }
            if (isDoc)
            {
                throw Invalid(fieldKey, path.With("/content"), "must have a \"content\" list (empty for an empty document)");
            }
            return;
        }
        if (content is not JsonArray items)
        {
            throw Invalid(fieldKey, path.With("/content"), "must be a list of nodes");
        }
        DropMarkOnlyText(items);
        if (atLeastOne && items.Count == 0)
        {
            throw Invalid(fieldKey, path.With("/content"), $"needs at least one {Describe(expected)}");
        }
        path.Push("content");
        for (var i = 0; i < items.Count; i++)
        {
            path.Push(i);
            CheckNode(fieldKey, path, items[i], expected, internalLink, topLevel: isDoc);
            path.Pop();
        }
        path.Pop();
    }

    /// <summary>
    /// Text nodes that held nothing but stega marks (07) brought along from the preview pane (<c>**Kari**</c> followed by
    /// a mark is a bold text and a text of only the mark) are dropped rather than refused as empty, and the neighbours
    /// they stood between are joined when they carry the same marks. A text node that was empty to begin with is left
    /// for <see cref="CheckNode"/> to refuse. Free for content without U+2064.
    /// </summary>
    private static void DropMarkOnlyText(JsonArray items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not JsonObject node || (string?)node["type"] != "text" || node["text"] is not JsonValue value ||
                value.GetValueKind() != JsonValueKind.String || value.GetValue<string>() is not { Length: > 0 } raw ||
                !raw.Contains(Stega.Delimiter, StringComparison.Ordinal) || Stega.Unmark(raw).Length > 0)
            {
                continue;
            }
            items.RemoveAt(i);
            if (i > 0 && i < items.Count && items[i - 1] is JsonObject before && items[i] is JsonObject after && Joinable(before, after))
            {
                before["text"] = (string?)before["text"] + (string?)after["text"];
                items.RemoveAt(i);
            }
            i--;
        }
    }

    /// <summary>Two text nodes with the same marks (none, or equal lists), which read as one.</summary>
    private static bool Joinable(JsonObject a, JsonObject b)
    {
        if ((string?)a["type"] != "text" || (string?)b["type"] != "text" || a["text"] is not JsonValue ta || b["text"] is not JsonValue tb ||
            ta.GetValueKind() != JsonValueKind.String || tb.GetValueKind() != JsonValueKind.String)
        {
            return false;
        }
        var ma = a["marks"] is JsonArray { Count: > 0 } x ? x : null;
        var mb = b["marks"] is JsonArray { Count: > 0 } y ? y : null;
        return (ma is null && mb is null) || (ma is not null && mb is not null && JsonNode.DeepEquals(ma, mb));
    }

    private static void CheckAttrs(string fieldKey, Pointer path, string type, JsonNode? attrs, IReadOnlyDictionary<string, AttrRule> rules)
    {
        if (attrs is null)
        {
            var missing = rules.FirstOrDefault(r => r.Value.Required);
            if (missing.Key is not null)
            {
                throw Invalid(fieldKey, path.With("/attrs"), $"has a '{type}' node without the required attribute '{missing.Key}'");
            }
            return;
        }
        if (attrs is not JsonObject obj)
        {
            throw Invalid(fieldKey, path.With("/attrs"), "must be an object");
        }
        for (var i = 0; i < obj.Count; i++)
        {
            var (key, value) = obj.GetAt(i);
            if (!rules.TryGetValue(key, out var rule))
            {
                throw Invalid(fieldKey, path.With($"/attrs/{key}"), $"has the attribute '{key}' on a '{type}' node, which the rich-text schema doesn't allow");
            }
            Unmark(obj, key);
            if (!rule.IsValid(value))
            {
                throw Invalid(fieldKey, path.With($"/attrs/{key}"), $"has '{key}' on a '{type}' node that isn't {rule.Expected}");
            }
        }
        foreach (var (key, rule) in rules)
        {
            if (rule.Required && !obj.ContainsKey(key))
            {
                throw Invalid(fieldKey, path.With("/attrs"), $"has a '{type}' node without the required attribute '{key}'");
            }
        }
    }

    private static void CheckMarks(string fieldKey, Pointer path, JsonNode? marks, bool allowMarks, Action<JsonObject, string>? internalLink)
    {
        if (marks is null)
        {
            return;
        }
        if (marks is not JsonArray list)
        {
            throw Invalid(fieldKey, path.With("/marks"), "must be a list of marks");
        }
        if (!allowMarks && list.Count > 0)
        {
            throw Invalid(fieldKey, path.With("/marks"), "has marks inside a code block, which doesn't allow them");
        }
        path.Push("marks");
        for (var i = 0; i < list.Count; i++)
        {
            path.Push(i);
            if (list[i] is not JsonObject mark || mark["type"] is not JsonValue typeValue || typeValue.GetValueKind() != JsonValueKind.String)
            {
                throw Invalid(fieldKey, path.ToString(), "must be a mark object with a string \"type\"");
            }
            var type = typeValue.GetValue<string>();
            for (var j = 0; j < i; j++)
            {
                // The marks before this one are mark objects with a string type (checked as the loop passed them).
                if (string.Equals((string?)list[j]!["type"], type, StringComparison.Ordinal))
                {
                    throw Invalid(fieldKey, path.ToString(), $"repeats the mark '{type}'");
                }
            }
            if (SimpleMarks.Contains(type))
            {
                CheckKeys(fieldKey, path, mark, MarkKeys);
                path.Pop();
                continue;
            }
            if (type != "link")
            {
                throw Invalid(fieldKey, path.ToString(), $"contains the mark '{type}', which the rich-text schema doesn't allow");
            }
            CheckKeys(fieldKey, path, mark, LinkMarkKeys);
            path.Push("attrs");
            CheckLink(fieldKey, path, mark["attrs"], internalLink);
            path.Pop();
            path.Pop();
        }
        path.Pop();
    }

    private static void CheckLink(string fieldKey, Pointer path, JsonNode? attrs, Action<JsonObject, string>? internalLink)
    {
        if (attrs is not JsonObject obj)
        {
            throw Invalid(fieldKey, path.ToString(), "must be a link with \"attrs\": { \"kind\": \"external\", \"href\": \"https://…\" }");
        }
        var kind = obj["kind"] is JsonValue k && k.GetValueKind() == JsonValueKind.String ? k.GetValue<string>() : null;
        if (kind is not ("internal" or "external"))
        {
            throw Invalid(fieldKey, path.With("/kind"), "must have a link kind of \"internal\" or \"external\"");
        }
        CheckKeys(fieldKey, path, obj, kind == "internal" ? InternalLinkKeys : ExternalLinkKeys,
            kind == "internal" ? InternalLinkWriteKeys : ExternalLinkKeys);
        if (obj.ContainsKey("title") && (obj["title"] is not JsonValue title || title.GetValueKind() != JsonValueKind.String))
        {
            throw Invalid(fieldKey, path.With("/title"), "must have a string link title (omit it when there is none)");
        }
        if (obj.TryGetPropertyValue("newTab", out var newTab))
        {
            if (newTab is not JsonValue flag || flag.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Invalid(fieldKey, path.With("/newTab"), "must have a boolean link newTab (omit it when false)");
            }
            if (flag.GetValueKind() == JsonValueKind.False)
            {
                obj.Remove("newTab");
            }
        }
        if (Unmark(obj, "title") && (string?)obj["title"] == "")
        {
            obj.Remove("title");
        }
        Unmark(obj, "href");
        if (kind == "internal")
        {
            // Servers fill in url beside ref when they read; it is never stored.
            obj.Remove("url");
            // A reference: { "id", "type"?, "sys"? } as returned, or a plain id. Stored as { "id", "type" }; the
            // target's title and URL are resolved when it is read.
            var id = obj["ref"] switch
            {
                JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
                JsonObject r when r["id"] is JsonValue v && v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
                _ => null,
            };
            if (id is null || !Guid.TryParse(id, out var target))
            {
                throw Invalid(fieldKey, path.With("/ref"), "must have an internal link \"ref\" with the target entry's \"id\"");
            }
            NormalizeLinkText(fieldKey, path, obj, "anchor", '#');
            NormalizeLinkText(fieldKey, path, obj, "query", '?');
            var normalized = new JsonObject { ["id"] = target.ToString() };
            if (obj["ref"] is JsonObject given && given["type"] is JsonValue type && type.GetValueKind() == JsonValueKind.String)
            {
                normalized["type"] = type.GetValue<string>();
            }
            obj["ref"] = normalized;
            internalLink?.Invoke(normalized, path.With("/ref"));
            return;
        }
        var href = obj["href"] is JsonValue h && h.GetValueKind() == JsonValueKind.String ? h.GetValue<string>() : null;
        if (string.IsNullOrWhiteSpace(href) || !IsSafeHref(href))
        {
            throw Invalid(fieldKey, path.With("/href"), "must have an href with a safe scheme (https, http, mailto, tel) or a relative path");
        }
    }

    /// <summary>Drops the stega marks (07) a string attribute brought along from the preview pane, as text's are; true when it had any. The node is the copy's.</summary>
    private static bool Unmark(JsonObject attrs, string name)
    {
        if (attrs[name] is not JsonValue value || value.GetValueKind() != JsonValueKind.String || value.GetValue<string>() is not { } raw ||
            !raw.Contains(Stega.Delimiter, StringComparison.Ordinal))
        {
            return false;
        }
        attrs[name] = Stega.Unmark(raw);
        return true;
    }

    private static void NormalizeLinkText(string fieldKey, Pointer path, JsonObject attrs, string name, char prefix)
    {
        if (!attrs.TryGetPropertyValue(name, out var raw))
        {
            return;
        }
        if (raw is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            throw Invalid(fieldKey, path.With($"/{name}"), $"must have a string link {name} (omit it when there is none)");
        }
        var (text, error) = ValueNormalizer.ParseLinkText(raw, prefix);
        if (error == ValueNormalizer.LinkTextError.Invalid)
        {
            throw Invalid(fieldKey, path.With($"/{name}"), "can't contain '#', whitespace, control characters, '(', ')', '<' or '>'");
        }
        if (text is null)
        {
            attrs.Remove(name);
        }
        else
        {
            attrs[name] = text;
        }
    }

    internal static bool IsSafeHref(string href) => Markdown.IsSafeHref(href);

    private static readonly string[] DocKeys = ["type", "attrs", "content"];
    private static readonly string[] LeafKeys = ["type", "attrs"];
    private static readonly string[] TextKeys = ["type", "text", "marks"];
    private static readonly string[] MarkKeys = ["type"];
    private static readonly string[] LinkMarkKeys = ["type", "attrs"];
    private static readonly string[] InternalLinkWriteKeys = ["kind", "ref", "title", "anchor", "query", "newTab"];
    private static readonly string[] InternalLinkKeys = [.. InternalLinkWriteKeys, "url"];
    private static readonly string[] ExternalLinkKeys = ["kind", "href", "title", "newTab"];

    private static void CheckKeys(string fieldKey, Pointer path, JsonObject obj, string[] allowed, string[]? listed = null)
    {
        for (var i = 0; i < obj.Count; i++)
        {
            var key = obj.GetAt(i).Key;
            if (Array.IndexOf(allowed, key) < 0)
            {
                throw Invalid(fieldKey, path.With($"/{key}"), $"has the property '{key}', which the rich-text schema doesn't allow here (allowed: {string.Join(", ", listed ?? allowed)})");
            }
        }
    }

    /// <summary>
    /// The JSON Pointer of the node being checked, kept as its segments while the walk goes down and back up, and written
    /// out only when something needs it (a problem, an internal link's place).
    /// </summary>
    private sealed class Pointer(string basePath)
    {
        private readonly List<(string? Name, int Index)> _segments = [];

        public void Push(string name) => _segments.Add((name, 0));

        public void Push(int index) => _segments.Add((null, index));

        public void Pop() => _segments.RemoveAt(_segments.Count - 1);

        /// <summary>The pointer with <paramref name="suffix"/> (<c>/attrs</c>) after it.</summary>
        public string With(string suffix) => ToString() + suffix;

        public override string ToString()
        {
            var text = new StringBuilder(basePath);
            foreach (var (name, index) in _segments)
            {
                text.Append('/');
                if (name is null)
                {
                    text.Append(index);
                }
                else
                {
                    text.Append(name);
                }
            }
            return text.ToString();
        }
    }

    /// <summary>What a content rule (<c>inline*</c>, <c>block+</c>) expects: its node or group without the count.</summary>
    private static string Expected(string contentRule) => contentRule switch
    {
        "block*" or "block+" => "block",
        "inline*" => "inline",
        "text*" => "text",
        "listItem+" => "listItem",
        "tableRow+" => "tableRow",
        "cell+" => "cell",
        _ => contentRule.TrimEnd('*', '+'),
    };

    private static string Describe(string expected) => expected switch
    {
        "block" => "a block node",
        "inline" => "an inline node",
        "text" => "a text node",
        "cell" => "a table cell",
        _ => $"a '{expected}' node",
    };

    private static ProblemException Invalid(string fieldKey, string pointer, string message) =>
        Fail.Validation(
            ValidationReason.FieldInvalid,
            "A field value is invalid",
            $"'{fieldKey}' {message}.",
            hint: "Rich text is ProseMirror-shaped JSON under the Aronia schema (version 1). See docs/spec/07-frontend.md#rich-text.",
            errors: [new ProblemError(pointer, "fieldInvalid", $"'{fieldKey}' {message}")]);
}
